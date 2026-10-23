using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CASCEdit.Helpers;
using CASCEdit.Structs;

namespace CASCEdit.Handlers
{
    public class LocalIndexHandler
    {
        public List<LocalIndexHeader> LocalIndices = new List<LocalIndexHeader>();

        private List<string> Files = new List<string>();

        public LocalIndexHandler()
        {
            CASContainer.Logger.LogInformation("Loading Local Indices...");
            GetFiles();
            Read();
        }

        public void Read()
        {
            foreach (var file in Files)
            {
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var br = new BinaryReader(fs, Encoding.ASCII))
                {
                    // header
                    LocalIndexHeader index = new LocalIndexHeader()
                    {
                        BaseFile = file,

                        HeaderHashSize = br.ReadUInt32(),
                        HeaderHash = br.ReadUInt32(),
                        _2 = br.ReadUInt16(),
                        BucketIndex = br.ReadByte(),
                        _4 = br.ReadByte(),
                        EntrySizeBytes = br.ReadByte(),
                        EntryOffsetBytes = br.ReadByte(),
                        EntryKeyBytes = br.ReadByte(),
                        ArchiveFileHeaderBytes = br.ReadByte(),
                        ArchiveTotalSizeMaximum = br.ReadUInt64(),
                        Padding = br.ReadBytes(8),
                        EntriesSize = br.ReadUInt32(),
                        EntriesHash = br.ReadUInt32()
                    };

                    // entries
                    br.BaseStream.Position = 0x28;
                    for (int i = 0; i < index.EntriesSize / 18; i++)
                    {
                        LocalIndexEntry entry = new LocalIndexEntry()
                        {
                            Key = br.ReadBytes(9),
                            ArchiveOffset = br.ReadUInt40BE(),
                            Size = br.ReadUInt32(),
                        };

                        index.Entries.Add(entry);
                    }

                    LocalIndices.Add(index);
                }
            }
        }

        public LocalIndexEntry GetIndexInfo(MD5Hash md5)
        {
            byte[] hash = md5.Value.Take(9).ToArray();
            var idx = LocalIndices.FirstOrDefault(x => x.BucketIndex == GetBucket(hash));
            return idx?.Entries.FirstOrDefault(x => x.Key.SequenceEqual(hash));
        }

        private void GetFiles()
        {
            string dataPath = Path.Combine(CASContainer.BasePath, "Data", "data");
            for (int i = 0; i < 0x10; i++)
            {
                var files = Directory.EnumerateFiles(dataPath, string.Format("{0:X2}*.idx", i));
                if (files.Any())
                    Files.Add(files.Last());
            }
        }

        private byte GetBucket(byte[] key)
        {
            byte a = key.Aggregate((x, y) => (byte)(x ^ y));
            return (byte)((a & 0xf) ^ (a >> 4));
        }
    }
}
