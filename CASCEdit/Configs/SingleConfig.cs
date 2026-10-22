using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CASCEdit.Handlers;
using CASCEdit.IO;

namespace CASCEdit.Configs
{
    public class SingleConfig
    {
        private readonly Dictionary<string, string> Data = new Dictionary<string, string>();
        private readonly List<string> Fields = new List<string>();
        private List<string> Lines;
        private string BaseFile;
        private string NewLineChar;
        private int DataLineIndex = -1;

        public string this[string key]
        {
            get => Data.ContainsKey(key) ? Data[key] : "";
            set
            {
                if (Data.ContainsKey(key))
                    Data[key] = value;
            }
        }

        public bool ContainsKey(string key) => Data.ContainsKey(key);

        /// <summary>
        /// Loads a PSV config keeping only the first row matching all filters.
        /// Filters on columns that don't exist or have an empty value are ignored.
        /// </summary>
        public SingleConfig(string file, string key, string value, params (string Key, string Value)[] filters)
        {
            BaseFile = file;

			Stream stream;

            if (Uri.IsWellFormedUriString(file, UriKind.Absolute)) // URLs require streaming
            {
                BaseFile = Path.Combine(CASContainer.Settings.OutputPath, Path.GetFileName(file)); // set the correct Output path
				stream = DataHandler.Stream(file);
            }
			else
			{
				stream = new FileStream(BaseFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); // get file stream
			}

			if(stream != null)
			{
				var allFilters = new[] { (key, value) }.Concat(filters).Where(x => !string.IsNullOrWhiteSpace(x.Item2)).ToArray();

				using (BinaryReader br = new BinaryReader(stream))
					Parse(br, allFilters);

				stream?.Close();
			}
			else
			{
				CASContainer.Logger.LogCritical($"Unable to download or open {file}.");
			}
		}

        public void Write()
        {
            var path = Helper.FixOutputPath(Path.Combine(CASContainer.Settings.OutputPath, Path.GetFileName(BaseFile)), "config");
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.NewLine = NewLineChar;

                for (int i = 0; i < Lines.Count; i++)
                {
                    if (i == DataLineIndex)
                    {
                        // fill all locales / just the data based on the config
                        switch (Path.GetFileNameWithoutExtension(BaseFile))
                        {
                            case "versions":
                                PopulateLocales("Region", writer);
                                break;
                            case "cdns":
                                PopulateLocales("Name", writer);
                                break;
                            default:
                                writer.Write(GetRow());
                                break;
                        }
                    }
                    else
                    {
                        writer.Write(Lines[i]);
                    }

                    if (i < Lines.Count - 1)
                        writer.WriteLine();
                }

                writer.Flush();
                stream.Flush();
            }
        }


        private void Parse(BinaryReader reader, (string Key, string Value)[] filters)
        {
			reader.BaseStream.Position = 0;

            string content = Encoding.UTF8.GetString(reader.ReadBytes((int)reader.BaseStream.Length)).TrimStart('﻿');

            NewLineChar = GetLineTerminator(content);
            Lines = content.Split(new string[] { NewLineChar }, StringSplitOptions.None).ToList();

            for (int i = 0; i < Lines.Count; i++)
            {
                // ignore comments (e.g. "## seqn = 123") and blank
                if (string.IsNullOrWhiteSpace(Lines[i]) || Lines[i].StartsWith("#"))
                    continue;

                string[] tokens = Lines[i].Split('|');

                if (Fields.Count == 0)
                {
                    // get header row
                    for (int x = 0; x < tokens.Length; x++)
                        Fields.Add(tokens[x].Split('!').First());
                    continue;
                }

                // only keep the first row matching all filters
                bool matches = DataLineIndex == -1 && filters.All(f =>
                {
                    int idx = Fields.IndexOf(f.Key);
                    return idx < 0 || (idx < tokens.Length && tokens[idx] == f.Value);
                });

                if (!matches)
                {
                    Lines.RemoveAt(i--);
                    continue;
                }

                DataLineIndex = i;
                for (int x = 0; x < tokens.Length && x < Fields.Count; x++)
                    Data[Fields[x]] = tokens[x];
            }

            if (Data.Count == 0)
                CASContainer.Logger.LogError($"Invalid config file: {Path.GetFileName(BaseFile)}");
        }

        private string GetRow() => string.Join("|", Fields.Select(x => this[x]));

        private string GetLineTerminator(string content)
        {
            if (content.Contains("\r\n"))
                return "\r\n";
            else if (content.Contains("\r") && !content.Contains("\n"))
                return "\r";
            else
                return "\n";
        }

        private void PopulateLocales(string key, TextWriter writer)
        {
            string[] locales = new[] { "eu", "tw", "us", "kr", "cn", "sg", "xx" };

            for (int i = 0; i < locales.Length; i++)
            {
                Data[key] = locales[i];
                writer.Write(GetRow());

                if (i < locales.Length - 1)
                    writer.WriteLine();
            }

        }
    }
}
