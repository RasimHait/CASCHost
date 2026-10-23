using CASCEdit.Helpers;

namespace CASCEdit
{
    public class CASResult
    {
        public MD5Hash EKey;
        public MD5Hash CEKey;
        public uint CompressedSize;
        public uint DecompressedSize;
        public string ESpec; // encoding specification of the written BLTE

        public string Path;
        public string OutPath;
		public bool HighPriority;
    }
}
