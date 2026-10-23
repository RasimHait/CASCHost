using CASCEdit.Structs;
using System.Collections.Generic;

namespace CASCEdit.Helpers
{
    public interface ICache
    {
        string Version { get; }
		HashSet<string> ToPurge { get; }
		IReadOnlyCollection<CacheEntry> Entries { get; }
		uint MaxId { get; }

        void AddOrUpdate(CacheEntry item);
        void Remove(string file);

        void Save();
        void Load();

        void Clean();
    }

}
