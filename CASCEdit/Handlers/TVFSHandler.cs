using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CASCEdit.Helpers;
using CASCEdit.IO;
using CASCEdit.Structs;

namespace CASCEdit.Handlers
{
	/// <summary>
	/// Keeps the TVFS manifests (vfs-root, vfs-N) in sync with the root (WoW 11.x+).
	/// The client finds the root through vfs-root's ".root" entry and files through the sub manifests,
	/// so both have to point at our content.
	/// </summary>
	public class TVFSHandler
	{
		private const string ROOT_NAME = ".root";
		private const string ESPEC = "z"; // DataHandler writes single chunk zlib BLTEs

		private static readonly Regex VFS_KEY = new Regex(@"^vfs-(\d+|root)$", RegexOptions.Compiled);

		private readonly TVFSManifest vfsRoot;
		private readonly string[] vfsRootKeys; // ckey, ekey

		public static bool IsUsed => CASContainer.BuildConfig.ContainsKey("vfs-root");

		public TVFSHandler()
		{
			vfsRootKeys = CASContainer.BuildConfig["vfs-root"].ToArray();
			vfsRoot = Load(vfsRootKeys[1], "vfs-root");
		}


		public List<CASResult> Write(IEnumerable<RootChange> changes, CASResult root)
		{
			var results = new List<CASResult>();
			var config = CASContainer.BuildConfig;

			// sub manifests are grouped like the root blocks: LocaleFlags + ContentFlags
			foreach (var group in changes.GroupBy(x => GetManifestName(x.Chunk)))
			{
				var file = vfsRoot.Files.FirstOrDefault(x => x.Name == group.Key);
				TVFSManifest manifest;
				string configKey;

				if (file != null)
				{
					string ekey = FindConfigKey(file.Spans[0].Container.EKey, out configKey);
					if (ekey == null)
					{
						CASContainer.Logger.LogWarning($"TVFS: build config has no key for manifest {group.Key}, skipping {group.Count()} changes.");
						continue;
					}

					var swLoad = System.Diagnostics.Stopwatch.StartNew();
					manifest = Load(ekey, group.Key);
					CASContainer.Logger.LogInformation($"TVFS: {group.Key} loaded {manifest.Files.Count} files in {swLoad.Elapsed.TotalSeconds:0.0}s");
				}
				else
				{
					// a block that has no manifest yet i.e. a new block
					manifest = new TVFSManifest() { Flags = vfsRoot.Flags, EKeySize = vfsRoot.EKeySize, PKeySize = vfsRoot.PKeySize };
					file = new TVFSFile() { Name = group.Key };
					vfsRoot.Files.Add(file);
					configKey = "vfs-" + (config.Keys.Select(x => VFS_KEY.Match(x)).Where(m => m.Success && m.Groups[1].Value != "root").Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max() + 1);
				}

				if (!manifest.CanEdit)
				{
					CASContainer.Logger.LogWarning($"TVFS: manifest {group.Key} has unsupported flags {manifest.Flags:X}, skipping.");
					continue;
				}

				var swEdit = System.Diagnostics.Stopwatch.StartNew();
				var removeNames = new HashSet<string>(StringComparer.Ordinal);
				var removeIds = new HashSet<string>(StringComparer.Ordinal);
				var added = new Dictionary<string, TVFSFile>(StringComparer.Ordinal);

				foreach (var change in group)
				{
					string fdid = change.FileDataId.ToString("X8");

					// remove the old entry
					if (change.OldCKey != null)
						removeNames.Add(fdid + change.OldCKey.ToString().ToUpperInvariant());

					// add the new one - every block of this manifest holding the FileDataId now has our content
					// so drop all of its entries, this also cleans up after builds made before TVFS support
					if (change.File != null)
					{
						string name = fdid + change.File.CEKey.ToString().ToUpperInvariant();
						removeIds.Add(fdid);
						added[name] = CreateFile(manifest, name, change.File);
					}
				}

				// a single pass, manifests hold up to ~2M files
				manifest.Files.RemoveAll(x => removeNames.Contains(x.Name) || (x.Name.Length >= 8 && removeIds.Contains(x.Name.Substring(0, 8))));
				manifest.Files.AddRange(added.Values);

				CASContainer.Logger.LogInformation($"TVFS: {group.Key} edited in {swEdit.Elapsed.TotalSeconds:0.0}s");

				var result = Save(manifest, group.Key);
				results.Add(result);

				// point vfs-root at the new manifest
				file.Spans.Clear();
				file.Spans.Add(CreateSpan(vfsRoot, result));
				SetConfig(configKey, result);

				CASContainer.Logger.LogInformation($"TVFS: {group.Key} ({configKey}) {group.Count()} changes, EKey: {result.EKey}");
			}

			// .root
			var rootFile = vfsRoot.Files.FirstOrDefault(x => x.Name == ROOT_NAME);
			if (rootFile != null && root != null)
			{
				rootFile.Spans.Clear();
				rootFile.Spans.Add(CreateSpan(vfsRoot, root));
			}

			var vfsRootResult = Save(vfsRoot, "vfs-root");
			results.Add(vfsRootResult);

			// vfs-root is also listed as one of the vfs-N keys
			FindConfigKey(vfsRootKeys[1].ToByteArray(), out string rootKey, "vfs-root");
			if (rootKey != null)
				SetConfig(rootKey, vfsRootResult);
			SetConfig("vfs-root", vfsRootResult);

			CASContainer.Logger.LogInformation($"TVFS: vfs-root EKey: {vfsRootResult.EKey} CEKey: {vfsRootResult.CEKey}");
			return results;
		}


		#region Helpers

		/// <summary>
		/// Sub manifest name for a root block e.g. 0001F3F600000000
		/// </summary>
		private string GetManifestName(RootChunk chunk)
		{
			uint contentFlags = CASContainer.RootHandler.Version == 2 ? chunk.ContentFlags1 : (uint)chunk.ContentFlags;
			return ((uint)chunk.LocaleFlags).ToString("X8") + contentFlags.ToString("X8");
		}

		private TVFSFile CreateFile(TVFSManifest manifest, string name, CASResult blte)
		{
			var file = new TVFSFile() { Name = name };
			file.Spans.Add(CreateSpan(manifest, blte));
			return file;
		}

		private TVFSSpan CreateSpan(TVFSManifest manifest, CASResult blte)
		{
			return new TVFSSpan()
			{
				ContentOffset = 0,
				ContentLength = blte.DecompressedSize,
				Container = new TVFSContainer()
				{
					EKey = blte.EKey.Value.Take(manifest.EKeySize).ToArray(),
					EncodedSize = blte.CompressedSize - 30, // BLTE minus header
					ESpecOffset = manifest.GetOrAddESpec(blte.ESpec ?? ESPEC),
					ContentSize = blte.DecompressedSize,
					CKey = blte.CEKey.Value,
				}
			};
		}

		private CASResult Save(TVFSManifest manifest, string name)
		{
			var sw = System.Diagnostics.Stopwatch.StartNew();
			byte[] data = manifest.Write();
			double serialise = sw.Elapsed.TotalSeconds;

			CASResult res = DataHandler.Write(WriteMode.CDN, new CASFile(data, EncodingType.ZLib, 9));
			CASContainer.Logger.LogInformation($"TVFS: {name} serialised in {serialise:0.0}s, compressed in {sw.Elapsed.TotalSeconds - serialise:0.0}s");
			using (var md5 = MD5.Create())
				res.CEKey = new MD5Hash(md5.ComputeHash(data));

			// remove our previous version of this manifest, the large ones are ~100MB
			string cacheName = "__TVFS_" + name + "__";
			var previous = CASContainer.Settings.Cache?.Entries.FirstOrDefault(x => x.Path == cacheName);
			if (previous != null && previous.EKey != res.EKey)
			{
				string old = Path.Combine(CASContainer.Settings.OutputPath, Helper.GetCDNPath(previous.EKey.ToString(), "data"));
				if (File.Exists(old))
					File.Delete(old);
			}

			CASContainer.Settings.Cache?.AddOrUpdate(new CacheEntry() { CEKey = res.CEKey, EKey = res.EKey, Path = cacheName });
			return res;
		}

		private void SetConfig(string key, CASResult res)
		{
			var config = CASContainer.BuildConfig;
			config.AddOrSet(key, res.CEKey.ToString(), res.EKey.ToString());
			config.AddOrSet(key + "-size", res.DecompressedSize.ToString(), (res.CompressedSize - 30).ToString());
		}

		/// <summary>
		/// Finds the vfs-N key whose EKey starts with the (partial) TVFS EKey, returns the full EKey
		/// </summary>
		private string FindConfigKey(byte[] partialEKey, out string key, string exclude = null)
		{
			string prefix = partialEKey.ToMD5String();
			var config = CASContainer.BuildConfig;

			foreach (var k in config.Keys)
			{
				if (k == exclude || !VFS_KEY.IsMatch(k) || k == "vfs-root")
					continue;

				var values = config[k];
				if (values.Count > 1 && values[1] != null && values[1].StartsWith(prefix))
				{
					key = k;
					return values[1];
				}
			}

			key = null;
			return null;
		}

		private static TVFSManifest Load(string ekey, string name)
		{
			string path = Helper.FixOutputPath(Path.Combine(CASContainer.Settings.SystemFilesPath, ekey), "data");

			// previously generated manifests live in the output
			string output = Path.Combine(CASContainer.Settings.OutputPath, Helper.GetCDNPath(ekey, "data"));
			if (!File.Exists(path) && File.Exists(output))
				path = output;

			if (!File.Exists(path))
			{
				string url = "/data/" + ekey.Substring(0, 2) + "/" + ekey.Substring(2, 2) + "/" + ekey;
				if (!DataHandler.Download(url, path))
					CASContainer.Logger.LogAndThrow(Logging.LogType.Critical, $"Unable to download TVFS manifest {name} ({ekey}).");
			}

			// straight into a buffer of the decoded size, the large manifests are ~150MB
			byte[] data;
			using (var blte = DataHandler.ReadDirect(path))
			{
				data = new byte[blte.Length];
				int read = 0;
				while (read < data.Length)
				{
					int count = blte.Read(data, read, Math.Min(1 << 20, data.Length - read));
					if (count <= 0)
						break;
					read += count;
				}
			}

			return new TVFSManifest(data);
		}

		#endregion
	}
}
