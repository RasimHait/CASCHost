using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using CASCEdit.Helpers;
using CASCEdit.Structs;

namespace CASCEdit.Handlers
{
	/// <summary>
	/// CDN archive index (offset bytes = 4) and loose file index (offset bytes = 0, "file-index")
	/// </summary>
	public class ArchiveIndexHandler
	{
		public List<IndexEntry> Entries = new List<IndexEntry>();
		public IndexFooter Footer = new IndexFooter();

		public readonly string BaseFile;
		const int FOOTER_SIZE = 20;

		private int BlockSize => (Footer._13 == 0 ? 4 : Footer._13) << 10;
		private int EntrySize => Footer.KeySize + Footer.Size + Footer.Offset;

		public ArchiveIndexHandler(string path = "", bool fileIndex = false)
		{
			BaseFile = path;

			if (fileIndex)
				Footer.Offset = 0;

			if (!string.IsNullOrWhiteSpace(path))
				Read();
		}


		private void Read()
		{
			using (FileStream stream = new FileStream(BaseFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
			using (var br = new BinaryReader(stream))
			{
				// Footer
				br.BaseStream.Position = br.BaseStream.Length - FOOTER_SIZE;
				Footer = new IndexFooter()
				{
					Version = br.ReadByte(),
					_11 = br.ReadByte(),
					_12 = br.ReadByte(),
					_13 = br.ReadByte(),
					Offset = br.ReadByte(),
					Size = br.ReadByte(),
					KeySize = br.ReadByte(),
					ChecksumSize = br.ReadByte(),
					EntryCount = br.ReadUInt32(),
				};
				Footer.FooterMD5 = br.ReadBytes(Footer.ChecksumSize);

				int entriesPerBlock = BlockSize / EntrySize;
				int blockCount = (int)((Footer.EntryCount + entriesPerBlock - 1) / entriesPerBlock);

				for (int i = 0; i < blockCount; i++)
				{
					br.BaseStream.Position = (long)i * BlockSize;

					for (int j = 0; j < entriesPerBlock && Entries.Count < Footer.EntryCount; j++)
					{
						byte[] key = br.ReadBytes(Footer.KeySize);

						IndexEntry entry = new IndexEntry()
						{
							EKey = new MD5Hash(key),
							Size = (uint)ReadBE(br, Footer.Size),
							Offset = (uint)ReadBE(br, Footer.Offset)
						};

						if (entry.EKey.IsEmpty)
							break;

						Entries.Add(entry);
					}
				}
			}
		}

		public string Write(string configKey = "archives")
		{
			using (var md5 = MD5.Create())
			using (var ms = new MemoryStream())
			using (var bw = new BinaryWriter(ms))
			{
				int checksumSize = Footer.ChecksumSize;
				int entriesPerBlock = BlockSize / EntrySize;

				Entries.Sort(new HashComparer());

				var toc = new List<byte[]>();
				var blockHashes = new List<byte[]>();
				uint offset = 0;

				for (int i = 0; i < Entries.Count; i += entriesPerBlock)
				{
					var block = Entries.Skip(i).Take(entriesPerBlock).ToList();
					long blockStart = bw.BaseStream.Position;

					foreach (var entry in block)
					{
						entry.Offset = offset;
						bw.Write(entry.EKey.Value, 0, Footer.KeySize);
						WriteBE(bw, entry.Size, Footer.Size);
						WriteBE(bw, entry.Offset, Footer.Offset);

						offset += entry.Size;
					}

					bw.Write(new byte[BlockSize - (bw.BaseStream.Position - blockStart)]); // pad to block size

					toc.Add(block.Last().EKey.Value.Take(Footer.KeySize).ToArray()); // last entry hash

					byte[] blockData = new byte[BlockSize];
					Buffer.BlockCopy(ms.GetBuffer(), (int)blockStart, blockData, 0, BlockSize);
					blockHashes.Add(md5.ComputeHash(blockData).Take(checksumSize).ToArray());
				}

				// TOC + block hashes
				long tocStart = bw.BaseStream.Position;
				bw.Write(toc.SelectMany(x => x).ToArray());
				bw.Write(blockHashes.SelectMany(x => x).ToArray());

				// TOC hash
				byte[] tocBytes = new byte[bw.BaseStream.Position - tocStart];
				Buffer.BlockCopy(ms.GetBuffer(), (int)tocStart, tocBytes, 0, tocBytes.Length);
				long posFooterStart = bw.BaseStream.Position;
				bw.Write(md5.ComputeHash(tocBytes).Take(checksumSize).ToArray());

				// Footer
				long posFooter = bw.BaseStream.Position;
				bw.Write(Footer.Version);
				bw.Write(Footer._11);
				bw.Write(Footer._12);
				bw.Write(Footer._13);
				bw.Write(Footer.Offset);
				bw.Write(Footer.Size);
				bw.Write(Footer.KeySize);
				bw.Write(Footer.ChecksumSize);
				bw.Write((uint)Entries.Count);
				bw.Write(new byte[checksumSize]); // Footer MD5 hash placeholder

				// Footer MD5 hash
				byte[] footerBytes = new byte[bw.BaseStream.Position - posFooter];
				Buffer.BlockCopy(ms.GetBuffer(), (int)posFooter, footerBytes, 0, footerBytes.Length);
				bw.BaseStream.Position = bw.BaseStream.Length - checksumSize;
				bw.Write(md5.ComputeHash(footerBytes).Take(checksumSize).ToArray());

				// filename is the MD5 of the TOC hash + footer
				byte[] filenameBytes = new byte[bw.BaseStream.Length - posFooterStart];
				Buffer.BlockCopy(ms.GetBuffer(), (int)posFooterStart, filenameBytes, 0, filenameBytes.Length);
				string filename = md5.ComputeHash(filenameBytes).ToMD5String();

				//Save file to output
				var path = Path.Combine(CASContainer.Settings.OutputPath, Helper.GetCDNPath(filename + ".index", "data"));
				using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
				{
					ms.Position = 0;
					ms.CopyTo(fs);
					fs.Flush();
				}

				//Update CDN Config
				if (configKey == "archives")
				{
					CASContainer.CDNConfig.RemoveArchive("archives", Path.GetFileNameWithoutExtension(BaseFile));
					CASContainer.CDNConfig.AddArchive("archives", filename, ms.Length);
				}
				else
				{
					CASContainer.CDNConfig.Set(configKey, filename);
					CASContainer.CDNConfig.Set(configKey + "-size", ms.Length.ToString());
				}

				return path;
			}
		}


		private static ulong ReadBE(BinaryReader br, int bytes)
		{
			ulong value = 0;
			for (int i = 0; i < bytes; i++)
				value = (value << 8) | br.ReadByte();
			return value;
		}

		private static void WriteBE(BinaryWriter bw, ulong value, int bytes)
		{
			for (int i = bytes - 1; i >= 0; i--)
				bw.Write((byte)(value >> (i * 8)));
		}
	}
}
