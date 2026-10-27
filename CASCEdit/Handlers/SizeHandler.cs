using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CASCEdit.Helpers;
using CASCEdit.IO;
using CASCEdit.Structs;

namespace CASCEdit.Handlers
{
	/// <summary>
	/// Size manifest ("DS", size in the build config) - partial EKey and encoded size of every file the client may fetch.
	/// Modern clients refuse to stream files missing from it.
	/// </summary>
	public class SizeHandler
	{
		private byte[] magic;
		private byte version;
		private byte ekeySize;
		private ulong totalSize;
		private readonly List<SizeEntry> entries = new List<SizeEntry>();
		private readonly List<DownloadTag> tags = new List<DownloadTag>();
		private readonly EncodingMap[] encodingMap;
		private readonly Dictionary<string, (byte[] EKey, uint Size, bool HighPriority)> pending = new Dictionary<string, (byte[], uint, bool)>(StringComparer.Ordinal);

		public bool Supported => version == 1;

		public SizeHandler(BLTEStream blte)
		{
			if (CASContainer.BuildConfig["size-size"][0] != null && blte.Length != long.Parse(CASContainer.BuildConfig["size-size"][0]))
				CASContainer.Settings?.Logger.LogAndThrow(Logging.LogType.Critical, "Size File is corrupt.");

			using (var br = new BinaryReader(blte))
			{
				magic = br.ReadBytes(2);
				version = br.ReadByte();

				if (!Supported)
				{
					CASContainer.Logger.LogWarning($"Size file version {version} is not supported, it will not be updated.");
					encodingMap = blte.EncodingMap.ToArray();
					return;
				}

				ekeySize = br.ReadByte();
				uint numEntries = br.ReadUInt32BE();
				ushort numTags = br.ReadUInt16BE();
				totalSize = br.ReadUInt40BE();

				int numMaskBytes = ((int)numEntries + 7) / 8;
				for (int i = 0; i < numTags; i++)
				{
					var tag = new DownloadTag()
					{
						Name = br.ReadCString(),
						Type = br.ReadUInt16BE(),
						BitMask = new BoolArray(br.ReadBytes(numMaskBytes))
					};

					while (tag.BitMask.Count > numEntries)
						tag.BitMask.RemoveAt(tag.BitMask.Count - 1);

					tags.Add(tag);
				}

				for (int i = 0; i < numEntries; i++)
					entries.Add(new SizeEntry() { EKey = br.ReadBytes(ekeySize), Size = br.ReadUInt32BE() });

				encodingMap = blte.EncodingMap.ToArray();
			}

			blte?.Dispose();
		}

		public void AddEntry(CASResult blte)
		{
			if (!Supported || blte == null)
				return;

			// checked against the existing entries in one pass on write, the manifest has millions
			string key = blte.EKey.ToString().Substring(0, ekeySize * 2);
			if (!pending.ContainsKey(key))
				pending.Add(key, (blte.EKey.Value.Take(ekeySize).ToArray(), blte.CompressedSize - 30, blte.HighPriority)); // BLTE minus header
		}

		private void ApplyPending()
		{
			if (pending.Count == 0)
				return;

			foreach (var entry in entries)
				pending.Remove(entry.EKey.ToMD5String());

			// the root leads the manifest like Blizzard's, everything else goes at the end
			var high = pending.Values.Where(x => x.HighPriority).Select(x => new SizeEntry() { EKey = x.EKey, Size = x.Size }).ToList();
			var low = pending.Values.Where(x => !x.HighPriority).Select(x => new SizeEntry() { EKey = x.EKey, Size = x.Size }).ToList();

			entries.InsertRange(0, high);
			entries.AddRange(low);
			foreach (var tag in tags)
			{
				bool value = tag.Name != "Alternate";
				for (int i = 0; i < high.Count; i++)
					tag.BitMask.Insert(0, value);
				for (int i = 0; i < low.Count; i++)
					tag.BitMask.Add(value);
			}

			totalSize += (ulong)high.Concat(low).Sum(x => (long)x.Size);
			pending.Clear();
		}

		public CASResult Write()
		{
			if (!Supported)
				return null;

			ApplyPending();

			byte[] data;
			using (var ms = new MemoryStream())
			using (var bw = new BinaryWriter(ms))
			{
				bw.Write(magic);
				bw.Write(version);
				bw.Write(ekeySize);
				bw.WriteUInt32BE((uint)entries.Count);
				bw.WriteUInt16BE((ushort)tags.Count);
				bw.WriteUInt40BE(totalSize);

				foreach (var tag in tags)
				{
					bw.Write(Encoding.UTF8.GetBytes(tag.Name));
					bw.Write((byte)0);
					bw.WriteUInt16BE(tag.Type);
					bw.Write(tag.BitMask.ToByteArray());
				}

				foreach (var entry in entries)
				{
					bw.Write(entry.EKey);
					bw.WriteUInt32BE(entry.Size);
				}

				data = ms.ToArray();
			}

			var map = encodingMap.FirstOrDefault() ?? new EncodingMap(EncodingType.ZLib, 9);
			CASResult res = DataHandler.Write(WriteMode.CDN, new CASFile(data, map.Type, map.CompressionLevel));
			using (var md5 = MD5.Create())
				res.CEKey = new MD5Hash(md5.ComputeHash(data));

			// remove our previous size manifest
			Helper.DeletePreviousOutput(CASContainer.BuildConfig["size"].ElementAtOrDefault(1), res.EKey);

			CASContainer.Logger.LogInformation($"Size: EKey: {res.EKey} CEKey: {res.CEKey}");
			CASContainer.BuildConfig.Set("size-size", res.DecompressedSize.ToString());
			CASContainer.BuildConfig.Set("size-size", (res.CompressedSize - 30).ToString(), 1);
			CASContainer.BuildConfig.Set("size", res.CEKey.ToString());
			CASContainer.BuildConfig.Set("size", res.EKey.ToString(), 1);
			return res;
		}

		private class SizeEntry
		{
			public byte[] EKey;
			public uint Size;
		}
	}
}
