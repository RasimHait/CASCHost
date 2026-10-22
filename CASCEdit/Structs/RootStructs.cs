using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CASCEdit.Handlers;
using CASCEdit.Helpers;

namespace CASCEdit.Structs
{
    [Flags]
    public enum LocaleFlags : uint
    {
        All = 0xFFFFFFFF,
        None = 0,
        enUS = 0x2,
        koKR = 0x4,
        frFR = 0x10,
        deDE = 0x20,
        zhCN = 0x40,
        esES = 0x80,
        zhTW = 0x100,
        enGB = 0x200,
        enCN = 0x400,
        enTW = 0x800,
        esMX = 0x1000,
        ruRU = 0x2000,
        ptBR = 0x4000,
        itIT = 0x8000,
        ptPT = 0x10000,
        All_WoW = enUS | koKR | frFR | deDE | zhCN | esES | zhTW | enGB | esMX | ruRU | ptBR | itIT | ptPT
    }

    [Flags]
    public enum ContentFlags : uint
    {
        None = 0,
        F00000001 = 0x1,
        F00000002 = 0x2,
        F00000004 = 0x4,
        LoadOnWindows = 0x8, // added in 7.2.0.23436
        LoadOnMacOS = 0x10, // added in 7.2.0.23436
        LowViolence = 0x80, // many models have this flag
        UpdatePlugin = 0x800,
        Encrypted = 0x8000000,
        NoNameHash = 0x10000000, // 8.2+ blocks without name hashes
        UncommonResolution = 0x20000000, // added in 21737
        Bundle = 0x40000000,
        NoCompression = 0x80000000 // sounds have this flag
    }

    public enum RootFormat
    {
        Legacy, // WoD - 8.1: no header, interleaved CKey + NameHash
        MFST, // 8.2+: 'TSFM' header with file counts, separate CKey and NameHash arrays
        MFSTExtended // 10.1.7+: 'TSFM' header with header size and version
    }

    public class RootChunk
    {
        public uint Count;
        public ContentFlags ContentFlags;
        public LocaleFlags LocaleFlags;
        public List<RootEntry> Entries = new List<RootEntry>();

        // root version 2 (11.1+) splits the content flags into three raw fields
        public uint ContentFlags1;
        public uint ContentFlags2;
        public byte ContentFlags3;

        public bool HasNameHashes = true; // false for 8.2+ blocks flagged NoNameHash
    }

    /// <summary>
    /// A root modification, mirrored into the TVFS manifests (11.x+)
    /// </summary>
    public class RootChange
    {
        public RootChunk Chunk;
        public uint FileDataId;
        public MD5Hash OldCKey; // null for new files
        public CASResult File; // null for removed files
    }

    public class RootEntry
    {
        public MD5Hash CEKey;
        public uint FileDataIdOffset;
        public ulong NameHash;

        public uint FileDataId;
        public string Path;
    }
}
