using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace CASCEdit.Handlers
{
	/// <summary>
	/// TACT virtual file system manifest (vfs-root / vfs-N in the build config, WoW 11.x+).
	/// WoW's vfs-root lists ".root" plus one sub manifest per root block (named LocaleFlags + ContentFlags as hex),
	/// sub manifests name their files as hex(FileDataId) + hex(CKey).
	/// </summary>
	public class TVFSManifest
	{
		public const uint MAGIC = 0x53465654; // 'TVFS'
		public const uint FLAG_INCLUDE_CKEY = 0x1;
		public const uint FLAG_WRITE_SUPPORT = 0x2;
		public const uint FLAG_PATCH_SUPPORT = 0x4;

		public byte Version = 1;
		public byte EKeySize = 9;
		public byte PKeySize = 9;
		public uint Flags = FLAG_INCLUDE_CKEY | FLAG_WRITE_SUPPORT | FLAG_PATCH_SUPPORT;

		/// <summary>Files sorted by name (ordinal)</summary>
		public List<TVFSFile> Files = new List<TVFSFile>();

		/// <summary>Raw ESpec string table, entries are referenced by byte offset</summary>
		public byte[] ESpecTable = new byte[0];

		/// <summary>Container (CFT) entries in file order, sorted by EKey</summary>
		public List<TVFSContainer> Containers = new List<TVFSContainer>();

		public bool CanEdit => (Flags & (FLAG_INCLUDE_CKEY | FLAG_WRITE_SUPPORT)) == (FLAG_INCLUDE_CKEY | FLAG_WRITE_SUPPORT);


		#region Read

		public TVFSManifest(byte[] data)
		{
			if (BitConverter.ToUInt32(data, 0) != MAGIC)
				throw new InvalidDataException("Not a TVFS manifest.");

			Version = data[4];
			EKeySize = data[6];
			PKeySize = data[7];
			Flags = BE32(data, 8);

			int pathOfs = (int)BE32(data, 12), pathSize = (int)BE32(data, 16);
			int vfsOfs = (int)BE32(data, 20);
			int cftOfs = (int)BE32(data, 28), cftSize = (int)BE32(data, 32);

			if ((Flags & FLAG_WRITE_SUPPORT) != 0)
			{
				int estOfs = (int)BE32(data, 38), estSize = (int)BE32(data, 42);
				ESpecTable = new byte[estSize];
				Buffer.BlockCopy(data, estOfs, ESpecTable, 0, estSize);
			}

			int cftWidth = OffsetWidth(cftSize);

			// paths -> vfs offsets
			var paths = new List<(string Name, uint VfsOffset)>();
			ReadPathNode(data, pathOfs, pathOfs + pathSize, "", paths);

			// spans, remembering which cft offsets are referenced
			var spans = new List<(TVFSFile File, uint ContentOffset, uint ContentLength, int CftOffset)>();
			foreach (var (name, vfsOffset) in paths)
			{
				var file = new TVFSFile() { Name = name };
				int p = vfsOfs + (int)vfsOffset;
				int count = data[p++];

				for (int i = 0; i < count; i++)
				{
					uint contentOffset = BE32(data, p);
					uint contentLength = BE32(data, p + 4);
					int cft = (int)ReadBE(data, p + 8, cftWidth);
					p += 8 + cftWidth;
					spans.Add((file, contentOffset, contentLength, cft));
				}

				Files.Add(file);
			}

			// containers are variable length (patch data) so slice between referenced offsets,
			// they reference the manifest's buffer instead of copying (large manifests have ~1.5M of them)
			var offsets = spans.Select(x => x.CftOffset).Distinct().OrderBy(x => x).ToList();
			var byOffset = new Dictionary<int, TVFSContainer>(offsets.Count);
			Containers.Capacity = offsets.Count;
			for (int i = 0; i < offsets.Count; i++)
			{
				int start = offsets[i];
				int end = i + 1 < offsets.Count ? offsets[i + 1] : cftSize;
				var container = new TVFSContainer(this, data, cftOfs + start, end - start);
				byOffset[start] = container;
				Containers.Add(container);
			}

			foreach (var (file, contentOffset, contentLength, cft) in spans)
				file.Spans.Add(new TVFSSpan() { ContentOffset = contentOffset, ContentLength = contentLength, Container = byOffset[cft] });
		}

		public TVFSManifest() { }

		private static void ReadPathNode(byte[] d, int pos, int end, string prefix, List<(string, uint)> output)
		{
			while (pos < end)
			{
				string name = prefix;

				if (d[pos] == 0) // path separator
				{
					name += "/";
					pos++;
				}

				if (pos < end && d[pos] != 0xFF)
				{
					int len = d[pos++];
					name += Encoding.ASCII.GetString(d, pos, len);
					pos += len;
				}

				if (pos < end && d[pos] == 0)
				{
					name += "/";
					pos++;
				}

				if (pos >= end || d[pos] != 0xFF)
					throw new InvalidDataException("Unsupported TVFS path table node.");

				uint value = BE32(d, pos + 1);
				pos += 5;

				if ((value & 0x80000000) != 0)
				{
					int childLength = (int)(value & 0x7FFFFFFF) - 4;
					ReadPathNode(d, pos, pos + childLength, name, output);
					pos += childLength;
				}
				else
				{
					output.Add((name, value));
				}
			}
		}

		#endregion


		#region Write

		public byte[] Write()
		{
			if (Files.Any(f => f.Name.Contains("/")))
				throw new NotSupportedException("Writing TVFS manifests with folders is not supported.");

			Files.Sort((x, y) => string.CompareOrdinal(x.Name, y.Name));

			// CFT - containers sorted by EKey, referenced by byte offset
			var used = new HashSet<TVFSContainer>(Files.SelectMany(f => f.Spans).Select(s => s.Container));
			Containers = Containers.Where(used.Contains).Concat(used.Except(Containers)).ToList();
			Containers.Sort((x, y) => x.EKeySpan.SequenceCompareTo(y.EKeySpan));

			int estWidth = OffsetWidth(ESpecTable.Length);
			byte[] cft;
			using (var ms = new MemoryStream())
			{
				foreach (var c in Containers)
				{
					c.WriteOffset = (int)ms.Length;
					c.WriteTo(ms, estWidth);
				}
				cft = ms.ToArray();
			}

			int cftWidth = OffsetWidth(cft.Length);

			// VFS table in path order
			var names = new string[Files.Count];
			var vfsOffsets = new uint[Files.Count];
			byte[] vfs;
			using (var ms = new MemoryStream())
			using (var bw = new BinaryWriter(ms))
			{
				for (int i = 0; i < Files.Count; i++)
				{
					var file = Files[i];
					names[i] = file.Name;
					vfsOffsets[i] = (uint)ms.Length;
					bw.Write((byte)file.Spans.Count);
					foreach (var span in file.Spans)
					{
						WriteBE(bw, span.ContentOffset, 4);
						WriteBE(bw, span.ContentLength, 4);
						WriteBE(bw, (uint)span.Container.WriteOffset, cftWidth);
					}
				}
				vfs = ms.ToArray();
			}

			// path table - radix tree of the sorted names
			int maxDepth;
			byte[] pathTable;
			using (var ms = new MemoryStream())
			using (var bw = new BinaryWriter(ms))
			{
				bw.Write((byte)0xFF);
				maxDepth = WriteFolder(bw, names, vfsOffsets, 0, names.Length, 0, 1);
				pathTable = ms.ToArray();
			}

			bool est = (Flags & FLAG_WRITE_SUPPORT) != 0;
			int headerSize = est ? 46 : 38;
			int pathOfs = headerSize;
			int estOfs = pathOfs + pathTable.Length;
			int cftOfs = estOfs + (est ? ESpecTable.Length : 0);
			int vfsOfs = cftOfs + cft.Length;

			using (var ms = new MemoryStream())
			using (var bw = new BinaryWriter(ms))
			{
				bw.Write(MAGIC);
				bw.Write(Version);
				bw.Write((byte)headerSize);
				bw.Write(EKeySize);
				bw.Write(PKeySize);
				WriteBE(bw, Flags, 4);
				WriteBE(bw, (uint)pathOfs, 4);
				WriteBE(bw, (uint)pathTable.Length, 4);
				WriteBE(bw, (uint)vfsOfs, 4);
				WriteBE(bw, (uint)vfs.Length, 4);
				WriteBE(bw, (uint)cftOfs, 4);
				WriteBE(bw, (uint)cft.Length, 4);
				WriteBE(bw, (uint)maxDepth, 2);
				if (est)
				{
					WriteBE(bw, (uint)estOfs, 4);
					WriteBE(bw, (uint)ESpecTable.Length, 4);
				}

				bw.Write(pathTable);
				if (est)
					bw.Write(ESpecTable);
				bw.Write(cft);
				bw.Write(vfs);

				return ms.ToArray();
			}
		}

		/// <summary>
		/// Writes a folder value followed by its children, returns the deepest folder level.
		/// names[start..end) are sorted and share their first `offset` characters.
		/// </summary>
		private static int WriteFolder(BinaryWriter bw, string[] names, uint[] values, int start, int end, int offset, int depth)
		{
			long valuePos = bw.BaseStream.Position;
			bw.Write(0u); // placeholder
			int maxDepth = depth;

			int i = start;
			while (i < end)
			{
				if (names[i].Length <= offset)
					throw new NotSupportedException("TVFS names that prefix other names are not supported.");

				// sorted, so names sharing the next character are contiguous
				char c = names[i][offset];
				int j = i + 1;
				while (j < end && names[j].Length > offset && names[j][offset] == c)
					j++;

				if (j - i == 1)
				{
					WriteName(bw, names[i], offset, names[i].Length - offset);
					bw.Write((byte)0xFF);
					WriteBE(bw, values[i], 4);
				}
				else
				{
					// common prefix of a sorted range is the common prefix of its first and last names
					string first = names[i], last = names[j - 1];
					int prefix = offset;
					while (prefix < first.Length && prefix < last.Length && first[prefix] == last[prefix])
						prefix++;

					for (int k = i; k < j; k++)
						if (names[k].Length == prefix)
							throw new NotSupportedException("TVFS names that prefix other names are not supported.");

					WriteName(bw, first, offset, prefix - offset);
					bw.Write((byte)0xFF);
					maxDepth = Math.Max(maxDepth, WriteFolder(bw, names, values, i, j, prefix, depth + 1));
				}

				i = j;
			}

			long folderEnd = bw.BaseStream.Position;
			bw.BaseStream.Position = valuePos;
			WriteBE(bw, 0x80000000u | (uint)(folderEnd - valuePos), 4);
			bw.BaseStream.Position = folderEnd;
			return maxDepth;
		}

		private static void WriteName(BinaryWriter bw, string name, int start, int length)
		{
			for (int i = 0; i < length; i += 255)
			{
				int part = Math.Min(255, length - i);
				bw.Write((byte)part);
				for (int k = 0; k < part; k++)
					bw.Write((byte)name[start + i + k]);
			}
		}

		#endregion


		#region ESpec

		/// <summary>Byte offset of an ESpec string in the table, adding it if missing</summary>
		public uint GetOrAddESpec(string espec)
		{
			var strings = Encoding.ASCII.GetString(ESpecTable).Split('\0');
			int offset = 0;
			foreach (var s in strings)
			{
				if (s == espec)
					return (uint)offset;
				offset += s.Length + 1;
			}

			var bytes = Encoding.ASCII.GetBytes(espec + "\0");
			uint result = (uint)ESpecTable.Length;
			ESpecTable = ESpecTable.Concat(bytes).ToArray();
			return result;
		}

		#endregion


		#region Helpers

		internal static int OffsetWidth(int size) => size > 0xFFFFFF ? 4 : size > 0xFFFF ? 3 : size > 0xFF ? 2 : 1;

		internal static uint BE32(byte[] d, int o) => (uint)(d[o] << 24 | d[o + 1] << 16 | d[o + 2] << 8 | d[o + 3]);

		internal static ulong ReadBE(byte[] d, int o, int width)
		{
			ulong v = 0;
			for (int i = 0; i < width; i++)
				v = (v << 8) | d[o + i];
			return v;
		}

		internal static void WriteBE(BinaryWriter bw, uint value, int width)
		{
			for (int i = width - 1; i >= 0; i--)
				bw.Write((byte)(value >> (i * 8)));
		}

		#endregion
	}

	public class TVFSFile
	{
		public string Name;
		public List<TVFSSpan> Spans = new List<TVFSSpan>();
	}

	public class TVFSSpan
	{
		public uint ContentOffset;
		public uint ContentLength;
		public TVFSContainer Container;
	}

	/// <summary>
	/// CFT entry: EKey, encoded size, [ESpec offset], content size, [CKey], patch data (kept raw).
	/// Entries read from a manifest reference its buffer, new entries set the fields.
	/// </summary>
	public class TVFSContainer
	{
		private byte[] ekey, ckey, patchData;
		private uint encodedSize, especOffset, contentSize;

		// original entry inside the manifest's buffer
		private readonly byte[] source;
		private readonly int offset, length, estWidth, ekeySize;
		private readonly bool editable;

		internal int WriteOffset; // offset in the CFT being written

		public TVFSContainer() { }

		internal TVFSContainer(TVFSManifest manifest, byte[] data, int offset, int length)
		{
			source = data;
			this.offset = offset;
			this.length = length;
			ekeySize = manifest.EKeySize;
			estWidth = TVFSManifest.OffsetWidth(manifest.ESpecTable.Length);
			editable = manifest.CanEdit;
		}

		internal ReadOnlySpan<byte> EKeySpan => source != null ? new ReadOnlySpan<byte>(source, offset, ekeySize) : ekey;

		public byte[] EKey
		{
			get => source != null ? EKeySpan.ToArray() : ekey;
			set => ekey = value;
		}

		public uint EncodedSize
		{
			get => source != null ? TVFSManifest.BE32(source, offset + ekeySize) : encodedSize;
			set => encodedSize = value;
		}

		public uint ESpecOffset
		{
			get => source != null ? (uint)TVFSManifest.ReadBE(source, offset + ekeySize + 4, estWidth) : especOffset;
			set => especOffset = value;
		}

		public uint ContentSize
		{
			get => source != null ? TVFSManifest.BE32(source, offset + ekeySize + 4 + estWidth) : contentSize;
			set => contentSize = value;
		}

		public byte[] CKey
		{
			get => source != null ? new ReadOnlySpan<byte>(source, offset + ekeySize + 8 + estWidth, 16).ToArray() : ckey;
			set => ckey = value;
		}

		public byte[] PatchData // patch count + patches
		{
			get
			{
				if (source == null)
					return patchData ?? new byte[] { 0 };
				int start = ekeySize + 8 + estWidth + 16;
				return new ReadOnlySpan<byte>(source, offset + start, length - start).ToArray();
			}
			set => patchData = value;
		}

		internal void WriteTo(Stream stream, int estWidth)
		{
			// unmodified entries are copied as is
			if (source != null && (estWidth == this.estWidth || !editable))
			{
				stream.Write(source, offset, length);
				return;
			}

			using (var bw = new BinaryWriter(stream, Encoding.ASCII, true))
			{
				bw.Write(EKey);
				TVFSManifest.WriteBE(bw, EncodedSize, 4);
				TVFSManifest.WriteBE(bw, ESpecOffset, estWidth);
				TVFSManifest.WriteBE(bw, ContentSize, 4);
				bw.Write(CKey);
				bw.Write(PatchData);
			}
		}
	}
}
