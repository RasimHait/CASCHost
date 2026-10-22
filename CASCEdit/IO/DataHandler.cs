using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using CASCEdit.Helpers;
using CASCEdit.Structs;
using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Collections.Concurrent;
using CASCEdit.Patch;
using System.Text.RegularExpressions;
using System.Threading.Tasks.Dataflow;

namespace CASCEdit.IO
{
	[Flags]
	public enum WriteMode
	{
		Data = 1,
		CDN = 2,
		AllFiles = Data | CDN
	}

	public class DataHandler
	{

		#region Read BLTE
		public static BLTEStream Read(string file, LocalIndexEntry index)
		{
			using (FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
			using (BinaryReader br = new BinaryReader(fs, Encoding.ASCII))
			{
				br.BaseStream.Position = (long)index.Offset;

				byte[] hash = br.ReadBytes(16);
				uint size = br.ReadUInt32();
				byte[] unknown = br.ReadBytes(0xA);
				byte[] data = br.ReadBytes((int)index.Size - 30);

				return new BLTEStream(new MemoryStream(data));
			}
		}

		public static BLTEStream ReadDirect(string file)
		{
            file = Helper.FixOutputPath(file, "data");
            return new BLTEStream(new MemoryStream(File.ReadAllBytes(file)));
		}

		public static void Extract(string file, string savepath, LocalIndexEntry index)
		{
			using (FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
			using (FileStream fout = new FileStream(savepath, FileMode.Create, FileAccess.Write))
			using (BinaryReader br = new BinaryReader(fs, Encoding.ASCII))
			{
				br.BaseStream.Position = (long)index.Offset;

				var hash = br.ReadBytes(16);
				uint size = br.ReadUInt32();
				byte[] unknown = br.ReadBytes(0xA);
				byte[] data = br.ReadBytes((int)index.Size - 30);

				fout.Write(data, 0, data.Length);
				fout.Flush();
			}
		}
		#endregion

		#region Download
		private const int DOWNLOAD_ATTEMPTS = 4;
		private static readonly TimeSpan READ_TIMEOUT = TimeSpan.FromSeconds(60);

		public static bool Download(string url, string savepath)
		{
			CASContainer.Logger.LogInformation($"Downloading {Path.GetFileName(url)}...");

			bool result = false;
			if (Uri.IsWellFormedUriString(url, UriKind.Absolute))
			{
				result = DoDownload(url, savepath);
			}
			else
			{
				// partial data is kept between hosts so the next host resumes where the last one failed
				foreach (var host in CASContainer.Settings.DownloadLocations ?? new HashSet<string>())
					if (result = DoDownload(host + url, savepath))
						break;
			}

			if (!result && File.Exists(savepath + ".part"))
				CASContainer.Logger.LogWarning($"{Path.GetFileName(url)} could only be partially downloaded ({new FileInfo(savepath + ".part").Length} bytes). " +
					"The CDNs no longer hold the whole file, this usually means Blizzard has purged this build.");

			return result;
		}

		private static readonly HttpClient httpClient = new HttpClient(new SocketsHttpHandler()
		{
			ConnectTimeout = TimeSpan.FromSeconds(20),
			PooledConnectionLifetime = TimeSpan.FromMinutes(5)
		})
		{
			Timeout = System.Threading.Timeout.InfiniteTimeSpan // large files are guarded by READ_TIMEOUT instead
		};

		public static MemoryStream Stream(string url)
		{
			try
			{
				using (var resp = httpClient.GetAsync(url).GetAwaiter().GetResult())
				{
					if (!resp.IsSuccessStatusCode)
						return null;

					var ms = new MemoryStream();
					resp.Content.CopyToAsync(ms).GetAwaiter().GetResult();
					ms.Position = 0;
					return ms;
				}
			}
			catch
			{
				return null;
			}
		}

		/// <summary>
		/// Downloads into a .part file, resuming with range requests when the connection drops mid file
		/// </summary>
		private static bool DoDownload(string url, string savepath)
		{
			string partpath = savepath + ".part";
			Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(savepath)));

			for (int attempt = 1; attempt <= DOWNLOAD_ATTEMPTS; attempt++)
			{
				try
				{
					long existing = File.Exists(partpath) ? new FileInfo(partpath).Length : 0;

					using (var request = new HttpRequestMessage(HttpMethod.Get, url))
					{
						if (existing > 0)
							request.Headers.Range = new RangeHeaderValue(existing, null);

						using (var cts = new CancellationTokenSource(READ_TIMEOUT))
						using (var resp = httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult())
						{
							cts.CancelAfter(System.Threading.Timeout.Infinite); // headers received, the body is guarded per read


							if (resp.StatusCode == HttpStatusCode.NotFound)
								return false; // not on this host - no point retrying

							if (!resp.IsSuccessStatusCode)
							{
								CASContainer.Logger.LogWarning($"{url}: HTTP {(int)resp.StatusCode}{(existing > 0 ? $" resuming at {existing}" : "")}.");
								if (existing > 0 || resp.StatusCode == HttpStatusCode.Forbidden)
									return false; // range not available here, try the next host
								continue;
							}

							// server ignored the range request, start over
							if (existing > 0 && resp.StatusCode != HttpStatusCode.PartialContent)
								existing = 0;

							long? total = resp.Content.Headers.ContentLength + existing;

							using (var stream = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
							using (var fs = new FileStream(partpath, existing > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read))
							{
								CopyWithTimeout(stream, fs, total, Path.GetFileName(url));

								if (total.HasValue && fs.Length != total.Value)
									throw new IOException($"connection closed at {fs.Length} of {total.Value} bytes");
							}
						}
					}

					File.Delete(savepath);
					File.Move(partpath, savepath);
					return true;
				}
				catch (Exception ex)
				{
					var reason = ex is OperationCanceledException ? "timed out" : (ex.InnerException ?? ex).Message;
					CASContainer.Logger.LogWarning($"{url}: attempt {attempt}/{DOWNLOAD_ATTEMPTS} failed - {reason}.");
					Thread.Sleep(TimeSpan.FromSeconds(2 * attempt));
				}
			}

			return false;
		}

		private static void CopyWithTimeout(Stream source, FileStream destination, long? total, string name)
		{
			byte[] buffer = new byte[1 << 20];
			long nextReport = 0;
			int read;

			while (true)
			{
				using (var cts = new CancellationTokenSource(READ_TIMEOUT)) // stalled connections
					read = source.ReadAsync(buffer, 0, buffer.Length, cts.Token).GetAwaiter().GetResult();

				if (read == 0)
					break;

				destination.Write(buffer, 0, read);

				// progress for large files
				if (total > 0x2000000 && destination.Length >= nextReport)
				{
					CASContainer.Logger.LogInformation($"{name}: {destination.Length * 100 / total.Value}% ({destination.Length >> 20} / {total.Value >> 20} MB)");
					nextReport = destination.Length + total.Value / 10;
				}
			}

			destination.Flush();
		}
		#endregion

		#region Write BLTE/CASC
		public static CASResult Write(WriteMode mode, params CASFile[] entries)
		{
			CASContainer.Logger.LogInformation("Writing data...");

			var path = Path.Combine(CASContainer.Settings.OutputPath, "Data", "data");
			string filename = "dummy.000";

			// single files are written like Blizzard's: 256K blocks with a block table ("b:{256K*=z}")
			string espec = null;
			if (entries.Length == 1 && entries[0].Split && entries[0].Raw != null)
			{
				espec = "b:{256K*=" + ((char)entries[0].Encoding).ToString().ToLowerInvariant() + "}";
				entries = entries[0].GetBlocks();
			}

			// blocks are independent, compress them on every core
			Parallel.ForEach(entries, entry => entry.Encode());

			// calculate local data file
			if (mode.HasFlag(WriteMode.Data))
			{
				Directory.CreateDirectory(path);

				long requiredBytes = entries.Sum(x => x.Data.Length) + 38 + (entries.Count() > 1 ? 5 : 0) + (entries.Count() * 24);
				if (mode.HasFlag(WriteMode.Data))
					filename = GetDataFile(requiredBytes);
			}

			using (var md5 = MD5.Create())
			using (MemoryStream ms = new MemoryStream())
			using (BinaryWriter bw = new BinaryWriter(ms, Encoding.ASCII))
			{
				bw.Seek(0, SeekOrigin.End);
				long posStart = bw.BaseStream.Position;

				// always with a block table - modern clients reject headerless BLTEs
				uint headersize = 24 * (uint)entries.Length + 12;

				// Archive Header
				bw.Write(new byte[16]); // MD5 hash
				bw.Write((uint)0); // Size
				bw.Write(new byte[0xA]); // Unknown

				// Header
				bw.Write(BLTEStream.BLTE_MAGIC);
				bw.WriteUInt32BE(headersize);

				// Chunkinfo
				if (headersize > 0)
				{
					bw.Write((byte)15); // Flags
					bw.WriteUInt24BE((uint)entries.Count());

					// Entries
					foreach (var entry in entries)
					{
						bw.WriteUInt32BE(entry.CompressedSize);
						bw.WriteUInt32BE(entry.DecompressedSize);
						bw.Write(md5.ComputeHash(entry.Data)); // Checksum
					}
				}

				// ESpec describing exactly how this BLTE is laid out - modern clients reject files that don't match
				espec = espec ?? GetESpec(entries, headersize);

				// Write data
				foreach (var entry in entries)
				{
					bw.Write(entry.Data);
					Array.Resize(ref entry.Data, 0);
				}

				// Compute header hash
				bw.BaseStream.Position = posStart + 30;
				byte[] buffer = new byte[(headersize == 0 ? bw.BaseStream.Length - bw.BaseStream.Position : headersize)];
				bw.BaseStream.Read(buffer, 0, buffer.Length);
				var hash = md5.ComputeHash(buffer);

				CASResult blte = new CASResult()
				{
					DecompressedSize = (uint)entries.Sum(x => x.DecompressedSize),
					CompressedSize = (uint)(bw.BaseStream.Length - posStart),
					EKey = new MD5Hash(hash),
					ESpec = espec
				};

				bw.BaseStream.Position = posStart;
				bw.Write(hash.Reverse().ToArray()); // Write Hash
				bw.Write(blte.CompressedSize); // Write Length

				// Update .data file
				if (mode.HasFlag(WriteMode.Data))
				{
					Directory.CreateDirectory(path);

					using (FileStream fs = new FileStream(Path.Combine(path, filename), FileMode.OpenOrCreate, FileAccess.ReadWrite))
					{
						fs.Seek(0, SeekOrigin.End);
						blte.Offset = (ulong)fs.Position;

						ms.Position = 0;
						ms.CopyTo(fs);
						fs.Flush();
					}
				}

				// Output raw
				if (mode.HasFlag(WriteMode.CDN))
				{
					blte.OutPath = Path.Combine(CASContainer.Settings.OutputPath, Helper.GetCDNPath(blte.EKey.ToString(), "data"));
					using (FileStream fs = new FileStream(blte.OutPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
					{
						ms.Position = 30; // Skip header
						ms.CopyTo(fs);
						fs.Flush();
					}
				}

				return blte;
			}
		}
		#endregion


		/// <summary>
		/// "z"/"n" for a single headerless block, otherwise "b:{size=z,...,*=n}" with each block's decompressed size
		/// </summary>
		private static string GetESpec(CASFile[] entries, uint headersize)
		{
			string Mode(CASFile file) => ((char)file.Data[0]).ToString().ToLowerInvariant();

			if (headersize == 0)
				return Mode(entries[0]);

			var blocks = entries.Select((e, i) => i == entries.Length - 1 ? $"*={Mode(e)}" : $"{e.DecompressedSize}={Mode(e)}");
			return "b:{" + string.Join(",", blocks) + "}";
		}

		private static string GetDataFile(long bytes)
		{
			string path = Path.Combine(CASContainer.BasePath, "Data", "data");
			string prevDataFile = Directory.EnumerateFiles(path, "data.*").OrderByDescending(x => x).First();
			long remaining = (0x40000000L - new FileInfo(prevDataFile).Length);

			if (remaining > bytes) // < 1GB space check
			{
				return prevDataFile;
			}
			else
			{
				int ext = int.Parse(Path.GetExtension(prevDataFile).TrimStart('.')) + 1;
				return Path.Combine(path, "data." + ext.ToString("D3")); // make a new .data file
			}
		}
	}
}
