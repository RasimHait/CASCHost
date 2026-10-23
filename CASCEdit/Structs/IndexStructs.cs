using CASCEdit.Helpers;

namespace CASCEdit.Structs
{
    public class IndexEntry
    {
        public MD5Hash EKey;
        public uint Offset;
        public uint Size;
    }

    public class IndexFooter
    {
        public byte Version = 1;
        public byte _11 = 0;
        public byte _12 = 0;
        public byte _13 = 4;
        public byte Offset = 4;
        public byte Size = 4;
        public byte KeySize = 16;
        public byte ChecksumSize = 8; // always <= 0x10
        public uint EntryCount = 0;
        public byte[] FooterMD5; // MD5[ChecksumSize]
    }
}
