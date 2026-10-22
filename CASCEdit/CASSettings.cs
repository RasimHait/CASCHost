using CASCEdit.Helpers;
using CASCEdit.Logging;
using CASCEdit.Structs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace CASCEdit
{
    public class CASSettings
    {
        public bool Basic { get; set; } = false;
        public string BasePath { get; set; }
        public string SystemFilesPath { get; set; }
        public string OutputPath { get; set; }
        public string PatchUrl { get; set; }
        public string Host { get; set; }
        public ICASCLog Logger { get; set; } = new ConsoleLogger();
        public ICache Cache { get; set; }
		public LocaleFlags Locale { get; set; } = LocaleFlags.enUS;
        public bool StaticMode { get; set; } = false;

        public string Product { get; set; } = ""; // TACT product code e.g. wow, wow_classic, wow_classic_era, wowf - empty uses the first active .build.info entry
        public string CDNPath { get; set; } = "tpr/wow"; // updated from the cdns file
        public string ListFilePath { get; set; } // optional community listfile (fileDataId;path) for 8.2+ clients
        public string ListFileUrl { get; set; } // downloaded to ListFilePath when missing or older than a week
        public string CustomListFilesPath { get; set; } // folder of fileDataId;path mapping files for custom content, defaults to SystemFiles\listfiles
        public bool ListBlizzardCDNs { get; set; } = false; // also list Blizzard's CDNs in cdns/.build.info - off when CASCHost proxies them


        public HashSet<string> DownloadLocations { get; set; }
		public HashSet<string> CDNs { get; set; }

		public void Format()
        {
            if (string.IsNullOrWhiteSpace(SystemFilesPath))
                OutputPath = BasePath;
            else if (!Directory.Exists(OutputPath))
                OutputPath = Path.Combine(BasePath, OutputPath);

            if (string.IsNullOrWhiteSpace(SystemFilesPath))
                SystemFilesPath = BasePath;
            else if (!Directory.Exists(SystemFilesPath))
                SystemFilesPath = Path.Combine(BasePath, SystemFilesPath);

            if (string.IsNullOrWhiteSpace(ListFilePath))
                ListFilePath = Path.Combine(SystemFilesPath, "listfile.csv");

            if (string.IsNullOrWhiteSpace(CustomListFilesPath))
                CustomListFilesPath = Path.Combine(SystemFilesPath, "listfiles");
        }

        /// <summary>
        /// Resolves the {product} placeholder of the patch url e.g. https://us.version.battle.net/v2/products/{product}
        /// </summary>
        public static string FormatPatchUrl(string url, string product)
        {
            if (string.IsNullOrWhiteSpace(url))
                return url;

            return url.Replace("{product}", string.IsNullOrWhiteSpace(product) ? "wow" : product).TrimEnd('/');
        }
    }
}
