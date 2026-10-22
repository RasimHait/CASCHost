using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace CASCHost
{
	/// <summary>
	/// Forwards CDN requests for files CASCHost doesn't host (keyrings, Blizzard archives etc) to Blizzard's CDNs.
	/// Modern clients only ask the first CDN listed so CASCHost has to behave like a complete CDN.
	/// </summary>
	public static class CDNProxy
	{
		private static readonly Regex CDN_PATH = new Regex(@"^/[\w\-/]+/(config|data|patch)/[0-9a-f]{2}/[0-9a-f]{2}/[0-9a-f]{32}(\.index)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
		private static readonly string[] FALLBACK_CDNS = { "level3.blizzard.com", "us.cdn.blizzard.com", "eu.cdn.blizzard.com" };

		private static readonly HttpClient httpClient = new HttpClient(new SocketsHttpHandler()
		{
			ConnectTimeout = TimeSpan.FromSeconds(20),
			AllowAutoRedirect = true,
			PooledConnectionLifetime = TimeSpan.FromMinutes(5)
		})
		{
			Timeout = System.Threading.Timeout.InfiniteTimeSpan
		};

		public static async Task Handle(HttpContext context, IWebHostEnvironment env)
		{
			string path = context.Request.Path.Value ?? "";

			if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) || !CDN_PATH.IsMatch(path))
			{
				context.Response.StatusCode = StatusCodes.Status404NotFound;
				return;
			}

			foreach (var host in GetUpstreamHosts(env))
			{
				try
				{
					using (var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), $"http://{host}{path}"))
					{
						if (context.Request.Headers.TryGetValue("Range", out var range))
							request.Headers.TryAddWithoutValidation("Range", range.ToString());

						using (var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted))
						{
							if (!response.IsSuccessStatusCode)
								continue;

							Startup.Logger.LogConsole($"Proxy {path} -> {host} ({(int)response.StatusCode})");

							context.Response.StatusCode = (int)response.StatusCode;
							context.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";

							if (response.Content.Headers.ContentLength.HasValue)
								context.Response.ContentLength = response.Content.Headers.ContentLength;
							if (response.Content.Headers.ContentRange != null)
								context.Response.Headers["Content-Range"] = response.Content.Headers.ContentRange.ToString();
							context.Response.Headers["Accept-Ranges"] = "bytes";

							if (!HttpMethods.IsHead(context.Request.Method))
								await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);

							return;
						}
					}
				}
				catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
				{
					if (context.Response.HasStarted)
						return; // can't switch host mid response, the client will retry

					Startup.Logger.LogConsole($"Proxy {path} -> {host} failed: {ex.Message}");
				}
			}

			Startup.Logger.LogConsole($"Proxy {path}: not found on any CDN");
			context.Response.StatusCode = StatusCodes.Status404NotFound;
		}

		/// <summary>
		/// Blizzard's hosts of the current build plus fallbacks, excluding CASCHost itself
		/// </summary>
		private static IEnumerable<string> GetUpstreamHosts(IWebHostEnvironment env)
		{
			var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Startup.Settings.HostDomain };
			foreach (var cdn in Startup.Settings.CDNs ?? new string[0])
				own.Add(cdn);

			return CASCEdit.CASContainer.UpstreamHosts.ToList()
				.Concat(FALLBACK_CDNS)
				.Where(x => !own.Contains(x))
				.Distinct(StringComparer.OrdinalIgnoreCase);
		}
	}
}
