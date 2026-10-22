using Microsoft.AspNetCore.Hosting;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Dynamic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace CASCHost
{
	public class AppSettings
	{
		public uint MinimumFileDataId { get; set; } // the minimum file id for new files
		public bool BNetAppSupport { get; set; } = false; // create install and download files?
		public bool StaticMode { get; set; } = false; // Build CDN file struct
        public string RebuildPassword { get; set; } = "";

		public string HostDomain { get; set; } // accessible address of this server
		public string[] CDNs { get; set; } // custom CDNs i.e. local client CASC archive clone
		public string Database { get; set; } = "mysql"; // "mysql" or "sqlite"
		public string SqlConnection { get; set; } // MySQL connection string
		public string SqliteFile { get; set; } = "caschost.db"; // SQLite database file, relative to CASCHost's folder
		public string PatchUrl { get; set; } // offical blizzard patch url i.e. https://us.version.battle.net/v2/products/{product}
		public string Product { get; set; } = ""; // TACT product i.e. wow, wow_classic, wow_classic_era, wow_anniversary, wowf - empty = first active .build.info entry
		public string Locale { get; set; } // preferred locale for content
		public string ListFile { get; set; } = ""; // optional listfile (fileDataId;path) used to replace unnamed 8.2+ files - defaults to SystemFiles\listfile.csv
		public string ListFileUrl { get; set; } = "https://github.com/wowdev/wow-listfile/releases/latest/download/community-listfile.csv"; // downloaded when missing or older than a week, empty disables
		public bool ProxyBlizzardCDN { get; set; } = true; // list only CASCHost in cdns and proxy Blizzard's files, false lists Blizzard's CDNs too (less traffic, broken streaming)

		public string[] DirectoryHash { get; set; } // hashes of directories for offline change detection
		
		public void Save(IWebHostEnvironment env)
		{
			if (CDNs == null)
				CDNs = new string[0];

			// add to expando to include root node when saving
			var obj = new ExpandoObject() as IDictionary<string, Object>;
			obj.Add(GetType().Name, this);

			using (FileStream fs = new FileStream(Path.Combine(env.ContentRootPath, "appsettings.json"), FileMode.Create, FileAccess.Write, FileShare.Read))
			using (StreamWriter sw = new StreamWriter(fs))
			{
				sw.Write(JsonConvert.SerializeObject(obj, Formatting.Indented));
				sw.Flush();
			}
		}
	}
}
