using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CASCEdit.Structs;
using CASCEdit.IO;

namespace CASCEdit.Handlers
{
	/// <summary>
	/// Custom files are served loose (Blizzard's archives and archive-group are kept as is) so they are listed in the file-index
	/// </summary>
	public class CDNIndexHandler
	{
		/// <summary>
		/// Adds loose (unarchived) files such as Root, Download and Install to the CDN's file-index (8.x+)
		/// </summary>
		public void UpdateFileIndex(IEnumerable<CASResult> entries)
		{
			string key = CASContainer.CDNConfig["file-index"].FirstOrDefault();
			if (string.IsNullOrWhiteSpace(key))
				return;

			CASContainer.Logger.LogInformation("Updating File Index...");

			string filename = key + ".index";
			string path = Path.Combine(CASContainer.Settings.OutputPath, Helper.GetCDNPath(filename, "data"));
			if (!File.Exists(path))
			{
				path = Path.Combine(CASContainer.Settings.SystemFilesPath, filename);
				if (!File.Exists(path) && !DataHandler.Download("/data/" + key.Substring(0, 2) + "/" + key.Substring(2, 2) + "/" + filename, path))
				{
					CASContainer.Logger.LogWarning($"Unable to download File Index {key}, removing it from the CDN Config.");
					CASContainer.CDNConfig.Remove("file-index");
					CASContainer.CDNConfig.Remove("file-index-size");
					return;
				}
			}

			var fileIndex = new ArchiveIndexHandler(path, true);
			foreach (var blte in entries.Where(x => x != null))
			{
				fileIndex.Entries.RemoveAll(x => x.EKey == blte.EKey);
				fileIndex.Entries.Add(new IndexEntry() { EKey = blte.EKey, Size = blte.CompressedSize - 30 });
			}

			string newpath = fileIndex.Write("file-index");

			// remove our previous file-index
			if (path.StartsWith(CASContainer.Settings.OutputPath) && !string.Equals(Path.GetFullPath(path), Path.GetFullPath(newpath), StringComparison.OrdinalIgnoreCase))
				File.Delete(path);

			CASContainer.Logger.LogInformation("File Index: " + Path.GetFileName(newpath));
		}
	}
}
