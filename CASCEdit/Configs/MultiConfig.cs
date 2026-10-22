using CASCEdit.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace CASCEdit.Configs
{
    public class MultiConfig
    {
        private readonly string BasePath;
        private readonly Dictionary<string, List<string>> Data = new Dictionary<string, List<string>>();
        public List<string> this[string key] => Data.ContainsKey(key) ? Data[key] : new List<string>(new string[2]);

        public MultiConfig(string file)
        {
            BasePath = file;

            using (Stream stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (BinaryReader br = new BinaryReader(stream))
            {
                string content = Encoding.UTF8.GetString(br.ReadBytes((int)stream.Length));
                string[] lines = content.Split('\n');

                foreach (var rawline in lines)
                {
                    string line = rawline.TrimEnd('\r');

                    if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#") || !line.Contains('='))
                    {
                        Data.Add($"_BLANK_{Data.Count}", new List<string>() { line });
                        continue;
                    }

                    string[] tokens = line.Split(new[] { '=' }, 2);
                    var values = tokens[1].Trim().Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    Data[tokens[0].Trim()] = values.ToList();
                }
            }
        }


        public bool ContainsKey(string key) => Data.ContainsKey(key);

        public void Set(string key, string value, int index = 0)
        {
            if (Data.ContainsKey(key) && index + 1 <= Data[key].Count)
                Data[key][index] = value;
        }

        public bool Remove(string key) => Data.Remove(key);

        public void AddOrSet(string key, params string[] values) => Data[key] = values.ToList();

        public IEnumerable<string> Keys => Data.Keys.Where(x => !x.StartsWith("_BLANK_"));

        /// <summary>
        /// Removes an archive from a list key and its paired "-index-size" key (e.g. archives / archives-index-size)
        /// </summary>
        public void RemoveArchive(string key, string archive)
        {
            if (!Data.ContainsKey(key) || string.IsNullOrWhiteSpace(archive))
                return;

            string sizeKey = key + "-index-size";
            int index = Data[key].IndexOf(archive);
            if (index < 0)
                return;

            Data[key].RemoveAt(index);
            if (Data.ContainsKey(sizeKey) && index < Data[sizeKey].Count)
                Data[sizeKey].RemoveAt(index);
        }

        /// <summary>
        /// Adds an archive to a list key, keeping it sorted and the paired "-index-size" key aligned
        /// </summary>
        public void AddArchive(string key, string archive, long indexSize)
        {
            if (!Data.ContainsKey(key))
                Data[key] = new List<string>();

            RemoveArchive(key, archive);

            var comparer = new HashComparer();
            var list = Data[key];
            int index = list.FindIndex(x => comparer.Compare(x, archive) > 0);
            if (index < 0)
                index = list.Count;

            list.Insert(index, archive);

            string sizeKey = key + "-index-size";
            if (Data.ContainsKey(sizeKey))
                Data[sizeKey].Insert(Math.Min(index, Data[sizeKey].Count), indexSize.ToString());
        }

        public MD5Hash GetKey(string key)
        {
            key = key.ToLowerInvariant();
            int index = (key == "encoding" ? 1 : 0); // encoding key is the second index

            if (Data.ContainsKey(key))
                return new MD5Hash(this[key][index].ToByteArray());

            return null;
        }

        public string Write()
        {
            using (var md5 = MD5.Create())
            using (var stream = new MemoryStream())
            using (TextWriter writer = new StreamWriter(stream))
            {
                writer.NewLine = "\n";

                for (int i = 0; i < Data.Count; i++)
                {
                    var data = Data.ElementAt(i);

                    if (data.Key.StartsWith("_BLANK_"))
                        writer.Write(string.Join(" ", data.Value));
                    else
                        writer.Write($"{data.Key} = {string.Join(" ", data.Value)}"); // write key value pair

                    if (i != Data.Count - 1)
                        writer.WriteLine();
                }

                writer.Flush();

                //Save file to disk
                string hash = md5.ComputeHash(stream.ToArray()).ToMD5String();
                var path = Helper.FixOutputPath(Path.Combine(CASContainer.Settings.OutputPath, hash), "config");

                File.Delete(Helper.FixOutputPath(Path.Combine(CASContainer.Settings.OutputPath, Path.GetFileName(BasePath)), "config")); // remove old

                using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read)) // save new
                {
                    stream.Position = 0;
                    stream.CopyTo(fs);
                    fs.Flush();
                }

                return hash;
            }
        }
    }
}
