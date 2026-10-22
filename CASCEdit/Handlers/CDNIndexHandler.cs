using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using CASCEdit.Helpers;
using CASCEdit.Structs;
using CASCEdit.IO;

namespace CASCEdit.Handlers
{
	public class CDNIndexHandler
	{
		public List<ArchiveIndexHandler> Archives = new List<ArchiveIndexHandler>();

		public CDNIndexHandler(bool load)
		{
			if (load)
			{
				CASContainer.Logger.LogInformation("Loading CDN Indices...");

				for (int i = 0; i < CASContainer.CDNConfig["archives"].Count; i++)
				{
					string archive = CASContainer.CDNConfig["archives"][i];
					string path = Path.Combine(CASContainer.BasePath, "Data", "indices", archive + ".index");

					Archives.Add(new ArchiveIndexHandler(path));
				}
			}
			else
			{
				Archives.Add(OpenOrCreate());
			}
		}


		public void CreateArchive(List<CASResult> entries)
		{
			ArchiveIndexHandler archive = Archives[0];

			//Remove missing existing entries
			archive.Entries.RemoveAll(x => !File.Exists(GetDataPath(x.EKey)));

			//Add entries
			foreach (var blte in entries)
			{
				if (!File.Exists(GetDataPath(blte.EKey)))
					continue;

				var entry = new IndexEntry()
				{
					EKey = blte.EKey,
					Size = blte.CompressedSize - 30, //BLTE minus header
				};

				archive.Entries.RemoveAll(x => x.EKey == entry.EKey);
				archive.Entries.Add(entry);
			}

			//Archive is now empty - better remove it
			if (archive.Entries.Count == 0)
			{
				if (File.Exists(archive.BaseFile))
					File.Delete(archive.BaseFile);
				CASContainer.CDNConfig.RemoveArchive("archives", Path.GetFileNameWithoutExtension(archive.BaseFile));
				return;
			}

			//Save
			string path = archive.Write();

			//Create data file
			CASContainer.Logger.LogInformation("Saving CDN Index data... This may take a while.");
			string datapath = Path.Combine(Path.GetDirectoryName(path), Path.GetFileNameWithoutExtension(path));
			using (var fs = new FileStream(datapath, FileMode.Create, FileAccess.Write, FileShare.Read))
			{
				fs.Position = 0;

				foreach (var entry in archive.Entries)
				{
					using (var entryStream = File.OpenRead(GetDataPath(entry.EKey)))
						entryStream.CopyTo(fs);
					fs.Flush();
				}
			}

			//Remove old
			if (!string.IsNullOrWhiteSpace(archive.BaseFile) && !string.Equals(Path.GetFullPath(archive.BaseFile), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
			{
				string oldata = Path.Combine(Path.GetDirectoryName(archive.BaseFile), Path.GetFileNameWithoutExtension(archive.BaseFile));
				File.Delete(archive.BaseFile);
				File.Delete(oldata);
			}

			CASContainer.Logger.LogInformation("CDN Index: " + Path.GetFileName(path));
		}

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

		public void RemoveEntry(MD5Hash hash)
		{
			Archives.ForEach(x => x.Entries.RemoveAll(y => y.EKey == hash));
		}


		private static string GetDataPath(MD5Hash ekey) => Path.Combine(CASContainer.Settings.OutputPath, Helper.GetCDNPath(ekey.ToString(), "data"));

		private ArchiveIndexHandler OpenOrCreate()
		{
			// our archive is the one listed in the CDN Config that exists in the output
			foreach (var archive in CASContainer.CDNConfig["archives"].Where(x => !string.IsNullOrWhiteSpace(x)))
			{
				string path = Path.Combine(CASContainer.Settings.OutputPath, Helper.GetCDNPath(archive + ".index", "data"));
				if (File.Exists(path))
					return new ArchiveIndexHandler(path);
			}

			return new ArchiveIndexHandler();
		}

	}
}
