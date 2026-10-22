using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CASCEdit.Structs;
using CASCEdit.Helpers;
using CASCEdit.Handlers;
using CASCEdit.Logging;
using CASCEdit.Configs;
using CASCEdit.Patch;
using CASCEdit.IO;
using System.Security.Cryptography;
using CASCEdit;
using System.Collections.Concurrent;
using System.Threading.Tasks.Dataflow;

namespace CASCEdit
{
    public static class CASContainer
    {
        public static CASSettings Settings { get; private set; }
        public static string BasePath => Settings.BasePath;
        public static ICASCLog Logger => Settings.Logger;

        // all regions share the same content, used when the region's own CDNs fail
        private static readonly string[] FALLBACK_CDNS = { "us.cdn.blizzard.com", "eu.cdn.blizzard.com", "level3.blizzard.com", "kr.cdn.blizzard.com" };

        public static SingleConfig BuildInfo { get; private set; }
        public static SingleConfig Versions { get; private set; }
        public static SingleConfig CDNs { get; private set; }

        /// <summary>Blizzard's CDN hosts of the last opened build, survives Close for the CDN proxy</summary>
        public static HashSet<string> UpstreamHosts { get; private set; } = new HashSet<string>();
        public static MultiConfig BuildConfig { get; private set; }
        public static MultiConfig CDNConfig { get; private set; }

        public static LocalIndexHandler LocalIndexHandler { get; private set; }
        public static CDNIndexHandler CDNIndexHandler { get; private set; }
        public static EncodingHandler EncodingHandler { get; private set; }
        public static RootHandler RootHandler { get; private set; }
        public static DownloadHandler DownloadHandler { get; private set; }
        public static InstallHandler InstallHandler { get; private set; }
        public static SizeHandler SizeHandler { get; private set; }

        public static void Open(CASSettings settings)
        {
            Settings = settings;
            Settings.Format();
            Logger.LogInformation("Loading Configs...");

            Settings.Cache?.Load();

            // the CDN Config always comes from Blizzard's build, only the file-index is changed
            string blizzardSystemPath = Settings.SystemFilesPath;

            // load previous build / blizzard build
            if (File.Exists(Path.Combine(Settings.OutputPath, Helper.GetCDNPath(".build.info"))))
            {
                LoadBuildInfo(Settings.OutputPath);

                if (BuildInfo["Version"] != Settings.Cache?.Version)
                {
                    Settings.Cache?.Clean();
                    LoadBuildInfo(Settings.SystemFilesPath);
                }
                else
                {
                    Settings.SystemFilesPath = Settings.OutputPath; //Update system path to latest output build
                }
            }
            else if (File.Exists(Path.Combine(settings.SystemFilesPath, ".build.info")))
            {
                LoadBuildInfo(Settings.SystemFilesPath);
            }
            else
            {
                LoadBuildInfo(BasePath);
            }

            if (BuildInfo == null || string.IsNullOrWhiteSpace(BuildInfo["Build Key"]))
                Logger.LogAndThrow(LogType.Critical, $"Unable to find an active .build.info entry{(string.IsNullOrWhiteSpace(Settings.Product) ? "" : " for product " + Settings.Product)}.");

            // multi product .build.info (8.x+) - lock onto the selected product
            if (string.IsNullOrWhiteSpace(Settings.Product))
                Settings.Product = BuildInfo["Product"];

            Logger.LogInformation($"Product: {(string.IsNullOrWhiteSpace(Settings.Product) ? "wow" : Settings.Product)}, Version: {BuildInfo["Version"]}, Region: {BuildInfo["Branch"]}");

            // load hosted configs if not basic
            if (!Settings.Basic)
            {
                Settings.PatchUrl = CASSettings.FormatPatchUrl(Settings.PatchUrl, Settings.Product);

                Versions = new SingleConfig(Settings.PatchUrl + "/versions", "Region", BuildInfo["Branch"]);
                CDNs = new SingleConfig(Settings.PatchUrl + "/cdns", "Name", BuildInfo["Branch"]);

                if (!string.IsNullOrWhiteSpace(CDNs["Path"]))
                    Settings.CDNPath = CDNs["Path"];

				// download urls - Hosts, then Servers (8.x+, includes https mirrors), then the other regions' CDNs
				var hosts = CDNs["Hosts"].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(x => $"http://{x}");
				var servers = CDNs["Servers"].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
					.Select(x => Uri.TryCreate(x, UriKind.Absolute, out Uri uri) ? uri.GetLeftPart(UriPartial.Authority) : null)
					.Where(x => x != null);
				var fallback = FALLBACK_CDNS.Select(x => $"http://{x}");

				Settings.DownloadLocations = new HashSet<string>(hosts.Concat(servers).Concat(fallback).Select(x => $"{x}/{CDNs["Path"]}"));

				// Blizzard's hosts - kept for the CDN proxy, only listed for the client when requested since
				// clients spread requests over every listed host and Blizzard's can't serve our files
				UpstreamHosts = new HashSet<string>(CDNs["Hosts"].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
				if (Settings.ListBlizzardCDNs)
					foreach (var c in UpstreamHosts)
						settings.CDNs.Add(c);
            }
            else if (!string.IsNullOrWhiteSpace(BuildInfo["CDN Path"]))
            {
                Settings.CDNPath = BuildInfo["CDN Path"];
            }

            LoadBuildConfig();
            LoadCDNConfig(blizzardSystemPath);
        }


        #region Load Configs
        private static void LoadBuildInfo(string path)
        {
            string buildInfoPath = Path.Combine(path, ".build.info");
            if (!File.Exists(buildInfoPath))
            {
                Logger.LogCritical("Missing Build Info", buildInfoPath);
                return;
            }

            BuildInfo = new SingleConfig(buildInfoPath, "Active", "1", ("Product", Settings.Product));
        }

        private static void LoadBuildConfig()
        {
            string buildKey = BuildInfo["Build Key"];
            string buildCfgPath = Path.Combine(Settings.SystemFilesPath, buildKey);
            string buildCfgLocalPath = Path.Combine(BasePath, "Data", "config", buildKey.Substring(0, 2), buildKey.Substring(2, 2), buildKey);

            if (File.Exists(buildCfgLocalPath))
            {
                BuildConfig = new MultiConfig(buildCfgLocalPath);
            }
            else
            {
                buildCfgPath = Helper.FixOutputPath(buildCfgPath, "config");

                if (!File.Exists(buildCfgPath))
                {
                    string url = "/config/" + buildKey.Substring(0, 2) + "/" + buildKey.Substring(2, 2) + "/" + buildKey;
                    if(!DataHandler.Download(url, buildCfgPath))
                        DownloadFailed($"Build Config {buildKey}");
                }

                BuildConfig = new MultiConfig(buildCfgPath);
            }
        }

        private static void LoadCDNConfig(string systemPath)
        {
            string cdnKey = BuildInfo["CDN Key"];
            string blizzardBuildInfo = Path.Combine(systemPath, ".build.info");
            if (systemPath != Settings.SystemFilesPath && File.Exists(blizzardBuildInfo))
            {
                var original = new SingleConfig(blizzardBuildInfo, "Active", "1", ("Product", Settings.Product));
                if (original["Version"] == BuildInfo["Version"] && !string.IsNullOrWhiteSpace(original["CDN Key"]))
                    cdnKey = original["CDN Key"];
                else
                    systemPath = Settings.SystemFilesPath;
            }

            string cdnCfgPath = Path.Combine(systemPath, cdnKey);
            string cdnCfgLocalPath = Path.Combine(BasePath, "Data", "config", cdnKey.Substring(0, 2), cdnKey.Substring(2, 2), cdnKey);

            if (File.Exists(cdnCfgLocalPath))
            {
                CDNConfig = new MultiConfig(cdnCfgLocalPath);
            }
            else
            {
                cdnCfgPath = Helper.FixOutputPath(cdnCfgPath, "config");

                if (!File.Exists(cdnCfgPath))
                {
                    string url = "/config/" + cdnKey.Substring(0, 2) + "/" + cdnKey.Substring(2, 2) + "/" + cdnKey;
                    if(!DataHandler.Download(url, cdnCfgPath))
                        DownloadFailed($"CDN Config {cdnKey}");
                }

                CDNConfig = new MultiConfig(cdnCfgPath);
            }
        }
        #endregion

        private static void DownloadFailed(string what)
        {
            Logger.LogAndThrow(LogType.Critical, $"Unable to download {what}. The build {BuildInfo?["Version"]} is no longer (fully) available on the CDNs - " +
                "update the client and its .build.info to the current build or extract the system files from a local install with CASCExtractor.");
        }

        #region Load Handlers
        public static void OpenLocalIndices()
        {
            LocalIndexHandler = new LocalIndexHandler();
        }

        public static void OpenCdnIndices(bool load)
        {
            if (CDNConfig != null)
                CDNIndexHandler = new CDNIndexHandler(load);
        }

        public static void OpenEncoding()
        {
            Logger.LogInformation("Loading Encoding...");

            string key = BuildConfig.GetKey("encoding").ToString();
            var path = Path.Combine(Settings.SystemFilesPath, key);

            LocalIndexEntry idxInfo = LocalIndexHandler?.GetIndexInfo(BuildConfig.GetKey("encoding"));
            if (idxInfo != null)
            {
                path = Path.Combine(BasePath, "Data", "data", string.Format("data.{0:D3}", idxInfo.Archive));
                EncodingHandler = new EncodingHandler(DataHandler.Read(path, idxInfo));
            }
            else
            {
                path = Helper.FixOutputPath(path, "data");

                if (!File.Exists(path))
                {
                    string url = "/data/" + key.Substring(0, 2) + "/" + key.Substring(2, 2) + "/" + key;
                    if(!DataHandler.Download(url, path))
                        DownloadFailed($"Encoding {key}");
                }

                EncodingHandler = new EncodingHandler(DataHandler.ReadDirect(path));
            }
        }

        public static void OpenRoot(LocaleFlags locale, uint minimumid = 0)
        {
            Logger.LogInformation("Loading Root...");

            var rootkey = BuildConfig.GetKey("root");
            if (!EncodingHandler.CEKeys.TryGetValue(rootkey, out EncodingCEKeyPageTable enc))
            {
                Logger.LogCritical($"Encoding missing Root {rootkey.ToString()}");
                return;
            }

            LocalIndexEntry idxInfo = LocalIndexHandler?.GetIndexInfo(enc.EKeys[0]);
            if (idxInfo != null)
            {
                var path = Path.Combine(BasePath, "Data", "data", string.Format("data.{0:D3}", idxInfo.Archive));
                RootHandler = new RootHandler(DataHandler.Read(path, idxInfo), locale, minimumid);
            }
            else
            {
                string key = enc.EKeys[0].ToString();
                string path = Path.Combine(Settings.SystemFilesPath, key);
                path = Helper.FixOutputPath(path, "data");

                if (!File.Exists(path))
                {
                    string url = "/data/" + key.Substring(0, 2) + "/" + key.Substring(2, 2) + "/" + key;
                    if(!DataHandler.Download(url, path))
                        DownloadFailed($"Root {key}");
                }

                RootHandler = new RootHandler(DataHandler.ReadDirect(path), locale, minimumid);
            }
        }

        public static void OpenDownload()
        {
            Logger.LogInformation("Loading Download...");

            var downloadkey = BuildConfig.GetKey("download");
            if (!EncodingHandler.CEKeys.TryGetValue(downloadkey, out EncodingCEKeyPageTable enc))
            {
                Logger.LogCritical($"Encoding missing Download {downloadkey.ToString()}");
                return;
            }

            LocalIndexEntry idxInfo = LocalIndexHandler?.GetIndexInfo(enc.EKeys[0]);
            if (idxInfo != null)
            {
                var path = Path.Combine(BasePath, "Data", "data", string.Format("data.{0:D3}", idxInfo.Archive));
                DownloadHandler = new DownloadHandler(DataHandler.Read(path, idxInfo));
            }
            else
            {
                string key = enc.EKeys[0].ToString();
                string path = Path.Combine(Settings.SystemFilesPath, key);
                path = Helper.FixOutputPath(path, "data");

                if (!File.Exists(path))
                {
                    string url = "/data/" + key.Substring(0, 2) + "/" + key.Substring(2, 2) + "/" + key;
                    if(!DataHandler.Download(url, path))
                        DownloadFailed($"Download {key}");
                }

                DownloadHandler = new DownloadHandler(DataHandler.ReadDirect(path));
            }
        }

        public static void OpenSize()
        {
            if (!BuildConfig.ContainsKey("size"))
                return;

            Logger.LogInformation("Loading Size...");

            var sizekey = BuildConfig.GetKey("size");
            if (!EncodingHandler.CEKeys.TryGetValue(sizekey, out EncodingCEKeyPageTable enc))
            {
                Logger.LogWarning($"Encoding missing Size {sizekey}, it will not be updated.");
                return;
            }

            string key = enc.EKeys[0].ToString();
            string path = Helper.FixOutputPath(Path.Combine(Settings.SystemFilesPath, key), "data");

            if (!File.Exists(path))
            {
                string url = "/data/" + key.Substring(0, 2) + "/" + key.Substring(2, 2) + "/" + key;
                if (!DataHandler.Download(url, path))
                    DownloadFailed($"Size {key}");
            }

            SizeHandler = new SizeHandler(DataHandler.ReadDirect(path));
        }

        public static void OpenInstall()
        {
            Logger.LogInformation("Loading Install...");

            var installkey = BuildConfig.GetKey("install");
            if (!EncodingHandler.CEKeys.TryGetValue(installkey, out EncodingCEKeyPageTable enc))
            {
                Logger.LogCritical($"Encoding missing Install {installkey.ToString()}");
                return;
            }

            LocalIndexEntry idxInfo = LocalIndexHandler?.GetIndexInfo(enc.EKeys[0]);
            if (idxInfo != null)
            {
                var path = Path.Combine(BasePath, "Data", "data", string.Format("data.{0:D3}", idxInfo.Archive));
                InstallHandler = new InstallHandler(DataHandler.Read(path, idxInfo));
            }
            else
            {
                string key = enc.EKeys[0].ToString();
                string path = Path.Combine(Settings.SystemFilesPath, key);
                path = Helper.FixOutputPath(path, "data");

                if (!File.Exists(path))
                {
                    string url = "/data/" + key.Substring(0, 2) + "/" + key.Substring(2, 2) + "/" + key;
                    if(!DataHandler.Download(url, path))
                        DownloadFailed($"Install {key}");
                }

                InstallHandler = new InstallHandler(DataHandler.ReadDirect(path));
            }
        }

        public static void DownloadInstallAssets()
        {
            Logger.LogInformation("Loading Install Assets...");

            List<string> assets = new List<string>()
            {
                { "blobs" },
                { "bgdl" },
                { "blob/game" },
                { "blob/install" }
            };

            foreach(string asset in assets)
            {
                string outPath = Path.Combine(Settings.OutputPath, Path.GetFileName(asset));

                if(Settings.StaticMode)
                {
                    outPath = Path.Combine(Settings.OutputPath, "wow", asset);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(outPath));

                if(!File.Exists(outPath)) {
                    // blobs are not served by the v2 version service anymore
                    if (!DataHandler.Download(Settings.PatchUrl + "/" + asset, outPath))
                        Logger.LogWarning($"Unable to download Install asset {asset}.");
                }
            }
        }
        #endregion


        #region Save CASC
        public static void Save()
		{
			Settings.Cache?.Clean();

            //Patch exe
            //Patcher.Run("http://" + CASContainer.Settings.Host);

            // Entries
            var entries = SaveEntries().Result;

			// Custom files stay loose and are listed in the file-index (below) so the CDN Config's
			// archives and archive-group stay Blizzard's - modern clients won't initialise without a valid archive-group

			// Root
			Settings.Logger.LogInformation("Starting Root.");
			RootHandler.ResolveListfile(entries.Select(x => x.Path));
			foreach (var entry in entries)
				RootHandler.AddEntry(entry.Path, entry);
			var rootResult = RootHandler.Write();
			entries.Add(rootResult); //Add to entry list

			// TVFS (11.x+) - the client resolves the root and files through vfs-root
			var tvfsManifests = new List<CASResult>();
			if (TVFSHandler.IsUsed)
			{
				Settings.Logger.LogInformation("Starting TVFS.");
				tvfsManifests = new TVFSHandler().Write(RootHandler.Changes, rootResult);
			}

			// Download - modern clients only fetch the root and game files listed here
			if (DownloadHandler != null)
			{
				Settings.Logger.LogInformation("Starting Download.");

				foreach (var entry in entries)
					DownloadHandler.AddEntry(entry);
				entries.Add(DownloadHandler.Write()); //Add to entry list
			}

			// Size - same files as the download, modern clients check it before streaming
			if (SizeHandler != null)
			{
				Settings.Logger.LogInformation("Starting Size.");

				foreach (var entry in entries.Where(x => !string.IsNullOrWhiteSpace(x.Path) || x.HighPriority))
					SizeHandler.AddEntry(entry);

				var sizeManifest = SizeHandler.Write();
				if (sizeManifest != null)
					entries.Add(sizeManifest);
			}

			// like Blizzard's, the TVFS manifests are fetched via the build config and not listed in the download
			entries.AddRange(tvfsManifests);

			if(InstallHandler != null)
			{
				Settings.Logger.LogInformation("Starting Install.");
				var installManifest = InstallHandler.Write(entries);

				if (installManifest != null) {
					entries.Add(installManifest); //Add to entry list
				}
			}

			// Encoding
			Settings.Logger.LogInformation("Starting Encoding.");
			foreach (var entry in entries)
				EncodingHandler.AddEntry(entry);
			entries.Insert(0, EncodingHandler.Write());

			// File Index (8.x+) - every file we produced is loose: custom files, root, encoding, download, install
			CDNIndexHandler?.UpdateFileIndex(entries);


			Settings.Logger.LogInformation("Starting Configs.");

			// CDN Config and Build Config patch entries are left as Blizzard's - they only apply to
			// Blizzard's own files and removing them breaks client initialisation

			string buildconfig = BuildConfig.Write();
			string cdnconfig = CDNConfig.Write();
			string version = BuildInfo["Version"];
			string servers = GetCDNServers();

			// Build Info - redundant
			BuildInfo["Build Key"] = buildconfig;
			BuildInfo["CDN Key"] = cdnconfig;
			BuildInfo["CDN Hosts"] = string.Join(" ", Settings.CDNs);
			BuildInfo["CDN Servers"] = servers;
			BuildInfo.Write();

			// CDNs file
			CDNs["Hosts"] = string.Join(" ", Settings.CDNs);
			CDNs["Servers"] = servers;
			CDNs.Write();

			// Versions file
			Versions["BuildConfig"] = buildconfig;
			Versions["CDNConfig"] = cdnconfig;
			Versions["VersionsName"] = version;
			Versions["BuildId"] = version.Split('.').Last();
			Versions.Write();

			// Done!
			Logger.LogInformation("CDN Config: " + cdnconfig);
			Logger.LogInformation("Build Config: " + buildconfig);

			// update Cache files
			Settings.Cache?.Save();

			// cleanup 
			entries.Clear();
			entries.TrimExcess();
			Close();
		}

		/// <summary>
		/// Builds the "Servers" column (8.x+) which modern clients prefer over "Hosts".
		/// Custom hosts are listed first followed by the original Blizzard servers if ListBlizzardCDNs is set.
		/// </summary>
		private static string GetCDNServers()
		{
			var original = !Settings.ListBlizzardCDNs ? new string[0] : (CDNs?["Servers"] ?? BuildInfo["CDN Servers"] ?? "")
				.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

			var originalHosts = (CDNs?["Hosts"] ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

			var custom = Settings.CDNs
				.Where(x => !originalHosts.Contains(x))
				.Select(x => x.Contains("://") ? $"{x}/?maxhosts=4" : $"http://{x}/?maxhosts=4");

			return string.Join(" ", custom.Concat(original).Distinct());
		}

		private async static Task<List<CASResult>> SaveEntries()
		{
			// generate BLTE encoded files
			ConcurrentBag<CASResult> entries = new ConcurrentBag<CASResult>();

			bool BuildBLTE(KeyValuePair<string, CASFile> file)
			{
				CASResult res = DataHandler.Write(WriteMode.CDN, file.Value);
				res.CEKey = file.Value.DataHash;
				res.Path = file.Key;
				//res.HighPriority // only used by download handler
				entries.Add(res);

				Logger.LogInformation($"{Path.GetFileName(res.Path)}: EKey: {res.EKey} CEKey: {res.CEKey}");
				return true;
			}

			if (Settings.StaticMode)
            {
                foreach (var file in RootHandler.NewFiles)
                    BuildBLTE(file);
            }
            else
            {
                // batch parallel blte encoding
                var encoder = new TransformBlock<KeyValuePair<string, CASFile>, bool>(
                    file => BuildBLTE(file),
                    new ExecutionDataflowBlockOptions { MaxDegreeOfParallelism = 500 }
                );

                var buffer = new BufferBlock<bool>();
                encoder.LinkTo(buffer);

                foreach (var file in RootHandler.NewFiles)
                    encoder.Post(file);

                encoder.Complete();
                await encoder.Completion;
            }


			RootHandler.NewFiles.Clear();
			return entries.ToList();
		}
		#endregion



        public static bool ExtractSystemFiles(string savepath)
        {
            if (Directory.Exists(savepath))
                Directory.Delete(savepath, true);
            Directory.CreateDirectory(savepath);

            Logger.LogInformation("Extracting System Files");

            OpenLocalIndices();

            // .build.info
			if(File.Exists(Path.Combine(BasePath, ".build.info")))
				File.Copy(Path.Combine(BasePath, ".build.info"), Path.Combine(savepath, ".build.info"), true);         

            // Build Config
            string buildKey = BuildInfo["Build Key"];
            string buildCfgLocalPath = Path.Combine(BasePath, "Data", "config", buildKey.Substring(0, 2), buildKey.Substring(2, 2), buildKey);
            if (File.Exists(buildCfgLocalPath))
            {
                File.Copy(buildCfgLocalPath, Path.Combine(savepath, buildKey), true);
            }
            else
            {
                Logger.LogCritical("Build Config missing.");
                return false;
            }

            // CDN Config
            string cdnKey = BuildInfo["CDN Key"];
            string cdnCfgLocalPath = Path.Combine(BasePath, "Data", "config", cdnKey.Substring(0, 2), cdnKey.Substring(2, 2), cdnKey);
            if (File.Exists(cdnCfgLocalPath))
            {
                File.Copy(cdnCfgLocalPath, Path.Combine(savepath, cdnKey), true);
            }
            else
            {
                Logger.LogCritical("CDN Config missing.");
                return false;
            }


            string path;

            // Encoding File
            LocalIndexEntry idxInfo = LocalIndexHandler?.GetIndexInfo(BuildConfig.GetKey("encoding"));
            if (idxInfo != null)
            {
                path = Path.Combine(BasePath, "Data", "data", string.Format("data.{0:D3}", idxInfo.Archive));
                DataHandler.Extract(path, Path.Combine(savepath, BuildConfig.GetKey("encoding").ToString()), idxInfo);
                OpenEncoding();
            }
            else
            {
                Logger.LogCritical("Encoding file missing.");
                return false;
            }

            // Root File
            var rootkey = BuildConfig.GetKey("root");
            if (EncodingHandler.CEKeys.TryGetValue(rootkey, out EncodingCEKeyPageTable enc))
            {
                idxInfo = LocalIndexHandler?.GetIndexInfo(enc.EKeys[0]);
                if (idxInfo != null)
                {
                    path = Path.Combine(BasePath, "Data", "data", string.Format("data.{0:D3}", idxInfo.Archive));
                    DataHandler.Extract(path, Path.Combine(savepath, enc.EKeys[0].ToString()), idxInfo);
                }
                else
                {
                    Logger.LogCritical("Root file missing.");
                    return false;
                }
            }

            // Install File
            var installkey = BuildConfig.GetKey("install");
            if (EncodingHandler.CEKeys.TryGetValue(installkey, out enc))
            {
                idxInfo = LocalIndexHandler?.GetIndexInfo(enc.EKeys[0]);
                if (idxInfo != null)
                {
                    path = Path.Combine(BasePath, "Data", "data", string.Format("data.{0:D3}", idxInfo.Archive));
                    DataHandler.Extract(path, Path.Combine(savepath, enc.EKeys[0].ToString()), idxInfo);
                }
                else
                {
                    Logger.LogCritical("Install file missing.");
                    return false;
                }
            }

            // Download File
            var downloadkey = BuildConfig.GetKey("download");
            if (EncodingHandler.CEKeys.TryGetValue(downloadkey, out enc))
            {
                idxInfo = LocalIndexHandler?.GetIndexInfo(enc.EKeys[0]);
                if (idxInfo != null)
                {
                    path = Path.Combine(BasePath, "Data", "data", string.Format("data.{0:D3}", idxInfo.Archive));
                    DataHandler.Extract(path, Path.Combine(savepath, enc.EKeys[0].ToString()), idxInfo);
                }
                else
                {
                    Logger.LogCritical("Download file missing.");
                    return false;
                }
            }

            return true;
        }


        public static void Close()
        {
            RootHandler?.NewFiles.Clear();

            Settings = null;

            BuildInfo = null;
            Versions = null;
            CDNs = null;
            BuildConfig = null;
            CDNConfig = null;

            LocalIndexHandler = null;
            CDNIndexHandler = null;
            DownloadHandler = null;
            InstallHandler = null;
            SizeHandler = null;

            EncodingHandler?.Dispose();
            RootHandler?.Dispose();

            // force GC
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }
}
