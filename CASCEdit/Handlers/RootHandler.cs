using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CASCEdit.Helpers;
using CASCEdit.Structs;
using System.Threading.Tasks;
using System.Diagnostics;
using CASCEdit.IO;

namespace CASCEdit.Handlers
{
	public class RootHandler : IDisposable
	{
		private const uint MFST_MAGIC = 0x4D465354; // 'TSFM' as stored on disk
		private const string FDID_DIRECTORY = "_fdid"; // files in this folder are matched by FileDataId e.g. _fdid\123456.blp

		public RootChunk GlobalRoot { get; private set; }
		public SortedDictionary<string, CASFile> NewFiles { get; private set; } = new SortedDictionary<string, CASFile>();
		public List<RootChunk> Chunks { get; private set; } = new List<RootChunk>();
		public RootFormat Format { get; private set; } = RootFormat.Legacy;
		public uint Version { get; private set; }
		public List<RootChange> Changes { get; private set; } = new List<RootChange>();

		private LocaleFlags locale;
		private uint maxId = 0;
		private readonly uint minimumId;
		private readonly EncodingMap encodingMap;
		private byte[] headerPadding = new byte[0]; // unknown trailing header bytes of the extended header
		private Dictionary<string, uint> listfile = new Dictionary<string, uint>();
		private HashSet<uint> listfileIds = new HashSet<uint>();
		private Dictionary<string, uint> customListfile = new Dictionary<string, uint>(StringComparer.Ordinal);
		private Dictionary<string, uint> wdtFileDataIds = new Dictionary<string, uint>(StringComparer.Ordinal);
		private readonly HashSet<uint> warnedWdtIds = new HashSet<uint>();

		public RootHandler()
		{
			GlobalRoot = new RootChunk() { ContentFlags = ContentFlags.None, LocaleFlags = LocaleFlags.All_WoW };
			Chunks.Add(GlobalRoot);
			encodingMap = new EncodingMap(EncodingType.ZLib, 9);
		}

		public RootHandler(Stream data, LocaleFlags locale, uint minimumid = 0)
		{
			this.minimumId = minimumid;
			this.locale = locale;

			BinaryReader stream = new BinaryReader(data);
			long length = stream.BaseStream.Length;

			ReadHeader(stream);

			while (stream.BaseStream.Position < length)
			{
				RootChunk chunk = ReadChunkHeader(stream);

				uint fileDataIndex = 0;
				for (int i = 0; i < chunk.Count; i++)
				{
					uint offset = stream.ReadUInt32();

					RootEntry entry = new RootEntry()
					{
						FileDataIdOffset = offset,
						FileDataId = fileDataIndex + offset
					};

					fileDataIndex = entry.FileDataId + 1;
					chunk.Entries.Add(entry);
				}

				if (Format == RootFormat.Legacy)
				{
					// interleaved CKey + NameHash
					foreach (var entry in chunk.Entries)
					{
						entry.CEKey = new MD5Hash(stream);
						entry.NameHash = stream.ReadUInt64();
					}
				}
				else
				{
					// all CKeys followed by all NameHashes (if present)
					foreach (var entry in chunk.Entries)
						entry.CEKey = new MD5Hash(stream);

					if (chunk.HasNameHashes)
						foreach (var entry in chunk.Entries)
							entry.NameHash = stream.ReadUInt64();
				}

				foreach (var entry in chunk.Entries)
					maxId = Math.Max(maxId, entry.FileDataId);

				Chunks.Add(chunk);
			}

			GlobalRoot = FindGlobalRoot();

			// set maxid from cache
			maxId = Math.Max(Math.Max(maxId, minimumid), CASContainer.Settings.Cache?.MaxId ?? 0);

			// store encoding map
			encodingMap = (data as BLTEStream)?.EncodingMap.FirstOrDefault() ?? new EncodingMap(EncodingType.ZLib, 9);

			LoadListfile();

			CASContainer.Logger.LogInformation($"Root: {Format} v{Version}, {Chunks.Count} blocks, {Chunks.Sum(x => x.Entries.Count)} entries.");

			stream?.Dispose();
			data?.Dispose();
		}


		#region Read Helpers

		private void ReadHeader(BinaryReader stream)
		{
			if (stream.BaseStream.Length < 4 || stream.ReadUInt32() != MFST_MAGIC)
			{
				stream.BaseStream.Position = 0;
				Format = RootFormat.Legacy;
				return;
			}

			uint field1 = stream.ReadUInt32();
			uint field2 = stream.ReadUInt32();

			// 10.1.7+ header: magic, headerSize, version, totalFileCount, namedFileCount, ...
			// 8.2 - 10.1.5 header: magic, totalFileCount, namedFileCount
			if (field2 == 1 || field2 == 2)
			{
				Format = RootFormat.MFSTExtended;
				Version = field2;

				stream.ReadUInt32(); // totalFileCount - recalculated on write
				stream.ReadUInt32(); // namedFileCount - recalculated on write

				int remaining = (int)field1 - 20;
				headerPadding = remaining > 0 ? stream.ReadBytes(remaining) : new byte[0];
				stream.BaseStream.Position = field1;
			}
			else
			{
				Format = RootFormat.MFST;
				Version = 0;
			}

			if (Version > 2)
				CASContainer.Logger.LogAndThrow(Logging.LogType.Critical, $"Unsupported root version {Version}.");
		}

		private RootChunk ReadChunkHeader(BinaryReader stream)
		{
			var chunk = new RootChunk() { Count = stream.ReadUInt32() };

			if (Version == 2)
			{
				chunk.LocaleFlags = (LocaleFlags)stream.ReadUInt32();
				chunk.ContentFlags1 = stream.ReadUInt32();
				chunk.ContentFlags2 = stream.ReadUInt32();
				chunk.ContentFlags3 = stream.ReadByte();
				chunk.ContentFlags = (ContentFlags)(chunk.ContentFlags1 | chunk.ContentFlags2 | ((uint)chunk.ContentFlags3 << 17));
			}
			else
			{
				chunk.ContentFlags = (ContentFlags)stream.ReadUInt32();
				chunk.LocaleFlags = (LocaleFlags)stream.ReadUInt32();
				chunk.ContentFlags1 = (uint)chunk.ContentFlags;
			}

			// legacy roots always contain name hashes
			chunk.HasNameHashes = Format == RootFormat.Legacy || !chunk.ContentFlags.HasFlag(ContentFlags.NoNameHash);

			return chunk;
		}

		/// <summary>
		/// Selects the block new files are added to: all locales, named, no special content flags.
		/// If none exists, a new block is created.
		/// </summary>
		private RootChunk FindGlobalRoot()
		{
			const ContentFlags allowed = ContentFlags.LoadOnWindows | ContentFlags.LoadOnMacOS;

			// version 2 (11.1+) blocks all carry extra content flags, use the main all locale block
			if (Version == 2)
			{
				var main = Chunks
					.Where(x => x.HasNameHashes && x.LocaleFlags == LocaleFlags.All_WoW && x.ContentFlags1 == 0)
					.OrderByDescending(x => x.Entries.Count)
					.FirstOrDefault();

				if (main != null)
					return main;
			}

			var global = Chunks
				.Where(x => x.HasNameHashes)
				.Where(x => (x.LocaleFlags & LocaleFlags.All_WoW) == LocaleFlags.All_WoW)
				.Where(x => (x.ContentFlags & ~allowed) == 0)
				.OrderBy(x => x.ContentFlags == ContentFlags.None ? 0 : 1)
				.ThenByDescending(x => x.Entries.Count)
				.FirstOrDefault();

			if (global == null)
			{
				CASContainer.Logger.LogInformation("Root: no suitable global block found, creating one.");
				global = new RootChunk() { ContentFlags = ContentFlags.None, LocaleFlags = LocaleFlags.All_WoW };
				Chunks.Add(global);
			}

			return global;
		}

		private void LoadListfile()
		{
			string path = CASContainer.Settings?.ListFilePath;
			string url = CASContainer.Settings?.ListFileUrl;
			if (string.IsNullOrWhiteSpace(path))
				return;

			// keep the listfile current, new builds add FileDataIds
			bool outdated = !File.Exists(path) || File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-7);
			if (outdated && !string.IsNullOrWhiteSpace(url))
			{
				CASContainer.Logger.LogInformation("Updating the listfile...");
				if (!DataHandler.Download(url, path))
					CASContainer.Logger.LogWarning($"Unable to download the listfile from {url}.");
			}

			if (!File.Exists(path))
				CASContainer.Logger.LogWarning("No listfile found, files without a name hash in the root can't be replaced by path.");
		}

		/// <summary>
		/// Reads the listfile keeping only the given paths (it has millions of entries) and every FileDataId
		/// </summary>
		public void ResolveListfile(IEnumerable<string> paths)
		{
			LoadCustomListfiles();
			ReadCommunityListfile(paths);

			// new files must not take ids that custom listfiles or WDTs have reserved
			var reserved = customListfile.Values.Concat(wdtFileDataIds.Values.Where(x => !listfileIds.Contains(x)));
			if (reserved.Any())
				maxId = Math.Max(maxId, reserved.Max());
		}

		private void ReadCommunityListfile(IEnumerable<string> paths)
		{
			string path = CASContainer.Settings?.ListFilePath;
			if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
				return;

			var wanted = new HashSet<string>(paths.Where(x => !string.IsNullOrWhiteSpace(x)).Select(NormalisePath), StringComparer.Ordinal);

			// community listfile format: fileDataId;path
			foreach (var line in File.ReadLines(path))
			{
				int idx = line.IndexOf(';');
				if (idx <= 0 || !uint.TryParse(line.AsSpan(0, idx), out uint id))
					continue;

				listfileIds.Add(id);

				if (wanted.Count > 0)
				{
					string name = NormalisePath(line.Substring(idx + 1));
					if (wanted.Contains(name))
						listfile[name] = id;
				}
			}

			CASContainer.Logger.LogInformation($"Listfile: {listfileIds.Count} entries, resolved {listfile.Count} of {wanted.Count} paths.");
		}

		/// <summary>
		/// fileDataId;path mapping files for custom content (i.e. exported by map editors), they take priority over everything but _fdid
		/// </summary>
		private void LoadCustomListfiles()
		{
			string dir = CASContainer.Settings?.CustomListFilesPath;
			if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
				return;

			foreach (var file in Directory.EnumerateFiles(dir).Where(x => x.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)))
			{
				int count = 0;
				foreach (var line in File.ReadLines(file))
				{
					int idx = line.IndexOf(';');
					if (idx <= 0 || !uint.TryParse(line.AsSpan(0, idx), out uint id))
						continue;

					string name = NormalisePath(line.Substring(idx + 1));
					if (customListfile.TryGetValue(name, out uint existing) && existing != id)
						CASContainer.Logger.LogWarning($"Custom listfile {Path.GetFileName(file)}: {name} is mapped to both {existing} and {id}, using {id}.");

					customListfile[name] = id;
					count++;
				}

				CASContainer.Logger.LogInformation($"Custom listfile {Path.GetFileName(file)}: {count} entries.");
			}
		}

		/// <summary>
		/// WDTs reference their map's files by FileDataId (lighting, wdl, tiles, minimaps...) - register those
		/// so the files next to the WDT get the ids it expects
		/// </summary>
		private void RegisterWdt(string cascpath, byte[] data)
		{
			string path = NormalisePath(cascpath);
			string map = Path.GetFileNameWithoutExtension(path);
			string dir = path.Substring(0, path.Length - Path.GetFileName(path).Length); // ".../world/maps/<map>/"

			// helper files (i.e. map_lgt.wdt) aren't map WDTs
			if (map.EndsWith("_lgt") || map.EndsWith("_occ") || map.EndsWith("_fogs") || map.EndsWith("_mpv"))
				return;

			// anything before world/maps (i.e. a mod folder) also prefixes the minimaps and map textures
			int worldIdx = dir.LastIndexOf("world/maps/", StringComparison.Ordinal);
			string prefix = worldIdx >= 0 ? dir.Substring(0, worldIdx) : "";

			var ids = new Dictionary<string, uint>(StringComparer.Ordinal);
			void Add(string name, uint id)
			{
				if (id != 0)
					ids[name] = id;
			}

			int pos = 0;
			while (pos + 8 <= data.Length)
			{
				string magic = new string(Encoding.ASCII.GetString(data, pos, 4).Reverse().ToArray());
				int size = BitConverter.ToInt32(data, pos + 4);
				int body = pos + 8;
				if (size < 0 || body + size > data.Length)
					break;

				if (magic == "MPHD" && size >= 32)
				{
					Add($"{dir}{map}_lgt.wdt", BitConverter.ToUInt32(data, body + 4));
					Add($"{dir}{map}_occ.wdt", BitConverter.ToUInt32(data, body + 8));
					Add($"{dir}{map}_fogs.wdt", BitConverter.ToUInt32(data, body + 12));
					Add($"{dir}{map}_mpv.wdt", BitConverter.ToUInt32(data, body + 16));
					Add($"{dir}{map}.tex", BitConverter.ToUInt32(data, body + 20));
					Add($"{dir}{map}.wdl", BitConverter.ToUInt32(data, body + 24));
					Add($"{dir}{map}.pd4", BitConverter.ToUInt32(data, body + 28));
				}
				else if (magic == "MAID" && size >= 64 * 64 * 32)
				{
					// [y][x] tiles: root, obj0, obj1, tex0, lod, map texture, map normal texture, minimap
					for (int i = 0; i < 64 * 64; i++)
					{
						int x = i % 64, y = i / 64, e = body + i * 32;
						string tile = $"{map}_{x}_{y}";
						Add($"{dir}{tile}.adt", BitConverter.ToUInt32(data, e));
						Add($"{dir}{tile}_obj0.adt", BitConverter.ToUInt32(data, e + 4));
						Add($"{dir}{tile}_obj1.adt", BitConverter.ToUInt32(data, e + 8));
						Add($"{dir}{tile}_tex0.adt", BitConverter.ToUInt32(data, e + 12));
						Add($"{dir}{tile}_lod.adt", BitConverter.ToUInt32(data, e + 16));
						Add($"{prefix}world/maptextures/{map}/{tile}.blp", BitConverter.ToUInt32(data, e + 20));
						Add($"{prefix}world/maptextures/{map}/{tile}_n.blp", BitConverter.ToUInt32(data, e + 24));
						Add($"{prefix}world/minimaps/{map}/map{x:D2}_{y:D2}.blp", BitConverter.ToUInt32(data, e + 28));
					}
				}

				pos = body + size;
			}

			foreach (var (name, id) in ids)
				wdtFileDataIds[name] = id;

			if (ids.Count > 0)
				CASContainer.Logger.LogInformation($"{cascpath}: {ids.Count} FileDataIds referenced by the WDT.");
		}

		private static string NormalisePath(string path) => path.Trim().Replace('\\', '/').ToLowerInvariant();

		/// <summary>
		/// Resolves a FileDataId for a path via the _fdid folder convention or the listfile.
		/// </summary>
		private bool TryGetFileDataId(string path, out uint fileDataId)
		{
			fileDataId = 0;
			string normalised = NormalisePath(path);

			if (normalised.StartsWith(FDID_DIRECTORY + "/"))
				return uint.TryParse(Path.GetFileNameWithoutExtension(normalised), out fileDataId);

			if (customListfile.TryGetValue(normalised, out fileDataId))
				return true;

			// ids from a WDT - unless it points at an existing game file, that would replace another map's file
			if (wdtFileDataIds.TryGetValue(normalised, out uint wdtId))
			{
				if (!listfileIds.Contains(wdtId))
				{
					fileDataId = wdtId;
					return true;
				}

				if (warnedWdtIds.Add(wdtId))
					CASContainer.Logger.LogWarning($"{path}: its WDT references the existing game file {wdtId}, not using it.");
			}

			return listfile.TryGetValue(normalised, out fileDataId);
		}

		#endregion


		public void RemoveDeleted()
		{
			if (CASContainer.Settings?.Cache == null)
				return;

			var entries = GlobalRoot.Entries.Where(x => x.FileDataId >= minimumId).ToList(); // avoid collection change errors
			foreach (var e in entries)
			{
				if (!CASContainer.Settings.Cache.HasId(e.FileDataId))
				{
					GlobalRoot.Entries.Remove(e);
					File.Delete(Path.Combine(CASContainer.Settings.OutputPath, Helper.GetCDNPath(e.CEKey.ToString(), "data")));
				}
			}

		}

		public void AddEntry(string path, CASResult file)
		{
			var cache = CASContainer.Settings.Cache;
			bool fdidPath = NormalisePath(path).StartsWith(FDID_DIRECTORY + "/");
			bool hasFileDataId = TryGetFileDataId(path, out uint listfileId);

			ulong namehash = fdidPath ? 0 : new Jenkins96().ComputeHash(path);

			// Select locales that match selected locale
			var chunks = Chunks.FindAll(chunk => chunk.LocaleFlags.HasFlag(locale));

			// match by name hash first, named files are still present in modern roots
			var entries = new List<(RootChunk Chunk, RootEntry Entry)>();
			if (!fdidPath)
				entries = chunks.Where(c => c.HasNameHashes).SelectMany(c => c.Entries.Select(e => (c, e))).Where(x => x.e.NameHash == namehash).ToList();

			// a path previously added as a new file (i.e. before the listfile was available) carries our name hash
			// with a made up FileDataId - drop it in favour of the listfile's
			if (hasFileDataId && !fdidPath)
			{
				var stale = entries.Where(x => x.Entry.FileDataId != listfileId && !listfileIds.Contains(x.Entry.FileDataId)).ToList();
				foreach (var (chunk, entry) in stale)
				{
					CASContainer.Logger.LogWarning($"{path}: replacing made up FileDataId {entry.FileDataId} with the listfile's {listfileId}.");
					chunk.Entries.Remove(entry);
					Changes.Add(new RootChange() { Chunk = chunk, FileDataId = entry.FileDataId, OldCKey = entry.CEKey });
				}

				entries = entries.Except(stale).ToList();
			}

			// 8.2+ most files have no name hash, fallback to FileDataId (listfile or _fdid folder)
			if (entries.Count == 0 && hasFileDataId)
				entries = chunks.SelectMany(c => c.Entries.Select(e => (c, e))).Where(x => x.e.FileDataId == listfileId).ToList();

			if (entries.Count == 0) { // New file, we need to create an entry for it
				if (fdidPath)
					CASContainer.Logger.LogWarning($"{path}: FileDataId {listfileId} does not exist, adding as a new file.");

				var cached = cache?.Entries.FirstOrDefault(x => x.Path == path);
				var fileDataId = Math.Max(maxId + 1, minimumId);

				if (hasFileDataId) {
					fileDataId = listfileId; // a real FileDataId always wins over a previously generated one
				} else if (cached != null && cached.FileDataId > 0) {
					fileDataId = cached.FileDataId;
				}

				if (!fdidPath && !hasFileDataId)
					CASContainer.Logger.LogWarning($"{path}: not found in the root{(listfileIds.Count == 0 ? " and no listfile is loaded" : ", listfile or custom listfiles")}, added as a new file with FileDataId {fileDataId}.");

				var entry = new RootEntry() {
					CEKey = file.CEKey,
					FileDataId = fileDataId,
					FileDataIdOffset = 0,
					NameHash = namehash,
					Path = path
				};

				GlobalRoot.Entries.Add(entry); // Insert into the Global Root
				maxId = Math.Max(entry.FileDataId, maxId); // Update the max id

				Changes.Add(new RootChange() { Chunk = GlobalRoot, FileDataId = entry.FileDataId, File = file });
				cache?.AddOrUpdate(new CacheEntry(entry, file.EKey));
			} else { // Existing file, we just have to update the data hash
				foreach (var (chunk, entry) in entries) {
					Changes.Add(new RootChange() { Chunk = chunk, FileDataId = entry.FileDataId, OldCKey = entry.CEKey, File = file });
					entry.CEKey = file.CEKey;
					entry.Path = path;
				}

				cache?.AddOrUpdate(new CacheEntry(entries[0].Entry, file.EKey));
			}
		}

		private void FixOffsets()
		{
			foreach (var root in Chunks)
			{
				root.Entries.Sort((x, y) => x.FileDataId.CompareTo(y.FileDataId));

				for (int i = 0; i < root.Entries.Count; i++)
				{
					uint expected = i == 0 ? 0 : root.Entries[i - 1].FileDataId + 1;
					root.Entries[i].FileDataIdOffset = root.Entries[i].FileDataId - expected;
				}
			}
		}

		public CASResult Write()
		{
			FixOffsets();

			using (var md5 = MD5.Create())
			using (MemoryStream ms = new MemoryStream())
			using (BinaryWriter bw = new BinaryWriter(ms))
			{
				// empty chunks are pointless
				Chunks.RemoveAll(x => x.Entries.Count == 0 && x != GlobalRoot);

				WriteHeader(bw);

				// write each chunk
				foreach (var c in Chunks)
				{
					if (c.Entries.Count == 0)
						continue;

					bw.Write((uint)c.Entries.Count);

					if (Version == 2)
					{
						bw.Write((uint)c.LocaleFlags);
						bw.Write(c.ContentFlags1);
						bw.Write(c.ContentFlags2);
						bw.Write(c.ContentFlags3);
					}
					else
					{
						bw.Write((uint)c.ContentFlags);
						bw.Write((uint)c.LocaleFlags);
					}

					foreach (var e in c.Entries)
						bw.Write(e.FileDataIdOffset);

					if (Format == RootFormat.Legacy)
					{
						foreach (var e in c.Entries)
						{
							bw.Write(e.CEKey.Value);
							bw.Write(e.NameHash);
						}
					}
					else
					{
						foreach (var e in c.Entries)
							bw.Write(e.CEKey.Value);

						if (c.HasNameHashes)
							foreach (var e in c.Entries)
								bw.Write(e.NameHash);
					}
				}

				// create CASCFile
				CASFile entry = new CASFile(ms.ToArray(), encodingMap.Type, encodingMap.CompressionLevel);

				// save and update Build Config
				CASResult res = DataHandler.Write(WriteMode.CDN, entry);
				res.CEKey = new MD5Hash(md5.ComputeHash(ms.ToArray()));
				res.HighPriority = true;
				CASContainer.BuildConfig.Set("root", res.CEKey.ToString());

				CASContainer.Logger.LogInformation($"Root: EKey: {res.EKey} CEKey: {res.CEKey}");

				// cache Root Hash
				CASContainer.Settings.Cache?.AddOrUpdate(new CacheEntry() { CEKey = res.CEKey, EKey = res.EKey, Path = "__ROOT__" });

				return res;
			}
		}

		private void WriteHeader(BinaryWriter bw)
		{
			if (Format == RootFormat.Legacy)
				return;

			uint totalFiles = (uint)Chunks.Sum(x => x.Entries.Count);
			uint namedFiles = (uint)Chunks.Where(x => x.HasNameHashes).Sum(x => x.Entries.Count);

			bw.Write(MFST_MAGIC);

			if (Format == RootFormat.MFSTExtended)
			{
				bw.Write((uint)(20 + headerPadding.Length)); // header size
				bw.Write(Version);
				bw.Write(totalFiles);
				bw.Write(namedFiles);
				bw.Write(headerPadding);
			}
			else
			{
				bw.Write(totalFiles);
				bw.Write(namedFiles);
			}
		}


		#region File Methods

		public BLTEStream OpenFile(string cascpath)
		{
			var entry = GetEntry(cascpath);
			if (entry != null && CASContainer.EncodingHandler.CEKeys.TryGetValue(entry.CEKey, out EncodingCEKeyPageTable enc))
			{
				LocalIndexEntry idxInfo = CASContainer.LocalIndexHandler.GetIndexInfo(enc.EKeys[0]);
				if (idxInfo != null)
				{
					var path = Path.Combine(CASContainer.BasePath, "Data", "data", string.Format("data.{0:D3}", idxInfo.Archive));
					return DataHandler.Read(path, idxInfo);
				}
				else
				{
					return DataHandler.ReadDirect(Path.Combine(CASContainer.Settings.OutputPath, Helper.GetCDNPath(enc.EKeys[0].ToString(), "data")));
				}
			}

			return null;
		}

		public void AddFile(string filepath, string cascpath, EncodingType encoding = EncodingType.ZLib, byte compression = 9)
		{
			if (!File.Exists(filepath))
				return;

			byte[] data = File.ReadAllBytes(filepath);
			if (cascpath.EndsWith(".wdt", StringComparison.OrdinalIgnoreCase))
				RegisterWdt(cascpath, data);

			NewFiles[cascpath] = new CASFile(data, encoding, compression);
		}

		public void RenameFile(string path, string newpath)
		{
			ulong hash = new Jenkins96().ComputeHash(path);
			ulong newhash = new Jenkins96().ComputeHash(newpath);

			foreach (var root in Chunks)
			{
				if (!root.HasNameHashes)
					continue;
				if (!root.LocaleFlags.HasFlag(locale) && root != GlobalRoot) // ignore incorrect locale and not global
					continue;

				var entries = root.Entries.Where(x => x.NameHash == hash);
				foreach (var entry in entries)
				{
					var blte = CASContainer.EncodingHandler.CEKeys[entry.CEKey].EKeys[0];
					entry.NameHash = newhash;
					entry.Path = newpath;

					CASContainer.Settings.Cache?.AddOrUpdate(new CacheEntry(entry, blte));
				}
			}
		}

		public void RemoveFile(string path)
		{
			ulong hash = new Jenkins96().ComputeHash(path);

			foreach (var root in Chunks)
			{
				if (!root.HasNameHashes)
					continue;

				var entries = root.Entries.Where(x => x.NameHash == hash).ToArray(); // should only ever be one but just incase
				foreach(var entry in entries)
				{
					if (CASContainer.EncodingHandler.CEKeys.TryGetValue(entry.CEKey, out EncodingCEKeyPageTable enc))
					{
						CASContainer.DownloadHandler?.RemoveEntry(enc.EKeys[0]); // remove from download
						CASContainer.CDNIndexHandler?.RemoveEntry(enc.EKeys[0]); // remove from cdn index
					}

					root.Entries.Remove(entry);
					Changes.Add(new RootChange() { Chunk = root, FileDataId = entry.FileDataId, OldCKey = entry.CEKey });
					CASContainer.Settings.Cache?.Remove(path);
				}
			}
		}

		#endregion


		#region Entry Methods

		public RootEntry GetEntry(string cascpath)
		{
			if (TryGetFileDataId(cascpath, out uint fileid) && NormalisePath(cascpath).StartsWith(FDID_DIRECTORY + "/"))
				return GetEntry(fileid);

			return GetEntry(new Jenkins96().ComputeHash(cascpath)) ?? (TryGetFileDataId(cascpath, out fileid) ? GetEntry(fileid) : null);
		}

		public RootEntry GetEntry(uint fileid) => Chunks.SelectMany(x => x.Entries).FirstOrDefault(x => x.FileDataId == fileid);

		public RootEntry GetEntry(ulong hash) => Chunks.Where(x => x.HasNameHashes).SelectMany(x => x.Entries).Where(x => x.NameHash == hash).OrderByDescending(x => x.FileDataId).FirstOrDefault();

		#endregion


		public void Dispose()
		{
			NewFiles.Clear();
			NewFiles = null;
			Chunks.Clear();
			Chunks.TrimExcess();
			Chunks = null;
			listfile.Clear();
			listfile = null;
			listfileIds.Clear();
			listfileIds = null;
			customListfile = null;
			wdtFileDataIds = null;
		}
	}
}
