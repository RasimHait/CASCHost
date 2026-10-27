using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CASCEdit.Helpers;
using CASCEdit.Structs;
using CASCEdit.IO;

namespace CASCEdit.Handlers
{
	public class DownloadHandler
	{
		public List<DownloadEntry> Entries = new List<DownloadEntry>();
		public List<DownloadTag> Tags = new List<DownloadTag>();

		private DownloadHeader Header;
		private EncodingMap[] EncodingMap;

		public DownloadHandler()
		{
			Header = new DownloadHeader();
			EncodingMap = new[]
			{
				new EncodingMap(EncodingType.None, 6),
				new EncodingMap(EncodingType.None, 6),
				new EncodingMap(EncodingType.ZLib, 9)
			};
		}

		public DownloadHandler(BLTEStream blte)
		{

			if (CASContainer.BuildConfig["download-size"][0] != null && blte.Length != long.Parse(CASContainer.BuildConfig["download-size"][0]))
				CASContainer.Settings?.Logger.LogAndThrow(Logging.LogType.Critical, "Download File is corrupt.");

			using (var br = new BinaryReader(blte))
			{
				Header = new DownloadHeader()
				{
					Header = br.ReadBytes(2),
					Version = br.ReadByte(),
					ChecksumSize = br.ReadByte(),
					HasChecksum = br.ReadByte(),
					NumEntries = br.ReadUInt32BE(),
					NumTags = br.ReadUInt16BE(),
				};

				if (Header.Version >= 2)
				{
					Header.NumFlags = br.ReadByte();
				}

				if (Header.Version >= 3)
				{
					Header.BasePriority = br.ReadByte();
					Header.Unknown_0D = br.ReadBytes(3);
				}

				if (Header.Version > 3)
					CASContainer.Settings?.Logger.LogAndThrow(Logging.LogType.Critical, $"Download file version {Header.Version} is not supported.");

				// entries
				for (int i = 0; i < Header.NumEntries; i++)
				{
					var entry = new DownloadEntry()
					{
						EKey = new MD5Hash(br),
						FileSize = br.ReadUInt40BE(),
						Priority = br.ReadByte()
					};

					if (Header.HasChecksum != 0)
					{
						entry.Checksum = br.ReadUInt32BE();
					}

					if (Header.Version >= 2)
					{
						entry.Flags = (DownloadFlags[])(object)br.ReadBytes(Header.NumFlags);
					}

					Entries.Add(entry);
				}

				// tags
				int numMaskBytes = ((int)Header.NumEntries + 7) / 8;
				for (int i = 0; i < Header.NumTags; i++)
				{
					var tag = new DownloadTag()
					{
						Name = br.ReadCString(),
						Type = br.ReadUInt16BE(),
						BitMask = new BoolArray(br.ReadBytes(numMaskBytes))
					};

					// We need to remove trailing bits from the padded byte array.
					while (tag.BitMask.Count != Entries.Count)
					{
						tag.BitMask.RemoveAt(tag.BitMask.Count - 1);
					}

					Tags.Add(tag);
				}

				EncodingMap = blte.EncodingMap.ToArray();
			}

			blte?.Dispose();
		}

		public void AddEntry(CASResult blte)
		{
			if (CASContainer.EncodingHandler.EKeys.ContainsKey(blte.EKey)) // skip existing
				return;

			// v3 stores priorities relative to the header's base priority
			int priority = (blte.HighPriority ? 0 : 1) + (Header.Version >= 3 ? (sbyte)Header.BasePriority : 0);

			var entry = new DownloadEntry()
			{
				EKey = blte.EKey,
				FileSize = blte.CompressedSize - 30,
				Flags = new DownloadFlags[Header.NumFlags],
				Priority = (byte)(sbyte)priority
			};

			if (Header.HasChecksum != 0)
			{
				//entry.Checksum =
			}

			// entries are ordered by priority, insert after the last entry of the same or higher priority
			int index = Entries.FindLastIndex(x => (sbyte)x.Priority <= (sbyte)entry.Priority) + 1;

			Entries.Insert(index, entry);

			foreach (var tag in Tags)
			{
				tag.BitMask.Insert(index, tag.Name != "Alternate");
			}
		}

		public void RemoveEntry(MD5Hash hash)
		{
			int index = Entries.FindIndex(x => x.EKey == hash);
			if (index > -1)
			{
				Entries.RemoveAt(index);
				Tags.ForEach(x => x.BitMask.RemoveAt(index));
			}
		}

		public CASResult Write()
		{
			byte[][] entries = new byte[EncodingMap.Length][];
			CASFile[] files = new CASFile[EncodingMap.Length];

			// header
			using (var ms = new MemoryStream())
			using (var bw = new BinaryWriter(ms))
			{
				bw.Write(Header.Header);
				bw.Write(Header.Version);
				bw.Write(Header.ChecksumSize);
				bw.Write(Header.HasChecksum);
				bw.WriteUInt32BE((uint)Entries.Count);
				bw.WriteUInt16BE((ushort)Tags.Count);

				if (Header.Version >= 2)
				{
					bw.Write(Header.NumFlags);
				}

				if (Header.Version >= 3)
				{
					bw.Write(Header.BasePriority);
					bw.Write(Header.Unknown_0D);
				}

				entries[0] = ms.ToArray();
				files[0] = new CASFile(entries[0], EncodingMap[0].Type, EncodingMap[0].CompressionLevel);
			}

			// files
			using (var ms = new MemoryStream())
			using (var bw = new BinaryWriter(ms))
			{
				foreach (var entry in Entries)
				{
					bw.Write(entry.EKey.Value);
					bw.WriteUInt40BE(entry.FileSize);
					bw.Write(entry.Priority);

					if (Header.HasChecksum != 0)
					{
						bw.WriteUInt32BE(entry.Checksum);
					}

					if (Header.Version >= 2)
					{
						bw.Write((byte[])(object)entry.Flags);
					}
				}

				entries[1] = ms.ToArray();
				files[1] = new CASFile(entries[1], EncodingMap[1].Type, EncodingMap[1].CompressionLevel);
			}

			// tags
			using (var ms = new MemoryStream())
			using (var bw = new BinaryWriter(ms))
			{
				foreach (var tag in Tags)
				{
					bw.Write(Encoding.UTF8.GetBytes(tag.Name));
					bw.Write((byte)0);
					bw.WriteUInt16BE(tag.Type);
					bw.Write(tag.BitMask.ToByteArray());
					tag.BitMask.Clear();
				}

				entries[2] = ms.ToArray();
				files[2] = new CASFile(entries[2], EncodingMap[2].Type, EncodingMap[2].CompressionLevel);
			}

			// write
			CASResult res = DataHandler.Write(WriteMode.CDN, files);
			using (var md5 = MD5.Create())
				res.CEKey = new MD5Hash(md5.ComputeHash(entries.SelectMany(x => x).ToArray()));

			// remove our previous download manifest (output files are named by their EKey)
			Helper.DeletePreviousOutput(CASContainer.BuildConfig["download"].ElementAtOrDefault(1), res.EKey);

			CASContainer.Logger.LogInformation($"Download: EKey: {res.EKey} CEKey: {res.CEKey}");
			CASContainer.BuildConfig.Set("download-size", res.DecompressedSize.ToString());
			CASContainer.BuildConfig.Set("download-size", (res.CompressedSize - 30).ToString(), 1);
			CASContainer.BuildConfig.Set("download", res.CEKey.ToString());
			CASContainer.BuildConfig.Set("download", res.EKey.ToString(), 1);

			Array.Resize(ref entries, 0);
			Array.Resize(ref files, 0);
			entries = null;
			files = null;
			return res;
		}
	}
}
