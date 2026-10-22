using CASCEdit.Helpers;
using CASCEdit.IO;
using CASCEdit.ZLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CASCEdit
{
    public class CASFile
    {
        public const int BLOCK_SIZE = 256 * 1024; // Blizzard's "b:{256K*=z}"

        public uint CompressedSize;
        public uint DecompressedSize;
        public byte[] Data; // encoded block (mode byte + payload), created on write
        public MD5Hash DataHash;

        /// <summary>
        /// When written on its own the file is split into 256K blocks like Blizzard's files
        /// </summary>
        public bool Split = true;

        internal readonly EncodingType Encoding;
        internal readonly byte Compression;
        internal byte[] Raw;

        public CASFile(byte[] data, EncodingType encoding, byte compression = 9)
        {
            if (encoding != EncodingType.None && encoding != EncodingType.ZLib)
                throw new NotImplementedException();

            Raw = data;
            Encoding = encoding;
            Compression = compression;
            DecompressedSize = (uint)data.Length;

            using (var md5 = MD5.Create())
                DataHash = new MD5Hash(md5.ComputeHash(data)); // get raw hash
        }

        /// <summary>
        /// Encodes the data into a BLTE block
        /// </summary>
        internal void Encode()
        {
            if (Data != null)
                return;

            byte[] payload = Encoding == EncodingType.ZLib ? ZLibCompress(Raw, Compression) : Raw;

            Data = new byte[payload.Length + 1];
            Data[0] = (byte)Encoding;
            Buffer.BlockCopy(payload, 0, Data, 1, payload.Length);
            CompressedSize = (uint)Data.Length;
            Raw = null;
        }

        /// <summary>
        /// Splits the content into BLOCK_SIZE blocks
        /// </summary>
        internal CASFile[] GetBlocks()
        {
            var blocks = new List<CASFile>();
            for (int offset = 0; offset < Raw.Length || blocks.Count == 0; offset += BLOCK_SIZE)
            {
                int length = Math.Min(BLOCK_SIZE, Raw.Length - offset);
                byte[] chunk = new byte[length];
                Buffer.BlockCopy(Raw, offset, chunk, 0, length);
                blocks.Add(new CASFile(chunk, Encoding, Compression));
            }
            return blocks.ToArray();
        }

        private byte[] ZLibCompress(byte[] data, int level = 9)
        {
            using (var ms = new MemoryStream())
            using (var t = new ZStreamWriter(ms, level))
            {
                t.Write(data, 0, data.Length);
                t.WriteToEnd();
                return ms.ToArray();
            }
        }

    }
}
