/*
TShock, a server mod for Terraria
Copyright (C) 2011-2019 Pryaxis & TShock Contributors

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <http://www.gnu.org/licenses/>.
*/
using IP2Proxy;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace TShockAPI
{
	/// <summary>
	/// Checks whether an IP address is a public proxy, a web proxy or a Tor exit node.
	/// Uses an IP2Proxy BIN database, the IP2Location.io API, or both, depending on the server configuration.
	/// </summary>
	public sealed class ProxyDetector : IDisposable
	{
		private const string ApiUrl = "https://api.ip2location.io/";
		private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(3);
		private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(6);
		private const int MaxCacheEntries = 10000;

		private readonly object _databaseLock = new object();
		private readonly object _cacheLock = new object();
		private readonly Dictionary<string, CacheEntry> _cache = new Dictionary<string, CacheEntry>();
		private readonly HttpClient _client;
		private Component _database;
		private bool _apiFailureLogged;

		private struct CacheEntry
		{
			public bool IsProxy;
			public DateTime Expires;
		}

		/// <summary>
		/// Gets whether an IP2Proxy BIN database is loaded.
		/// </summary>
		public bool DatabaseLoaded => _database != null;

		/// <summary>
		/// Gets whether IP2Location.io API lookups are enabled.
		/// </summary>
		public bool ApiEnabled { get; }

		/// <summary>
		/// Gets whether at least one proxy detection source is available.
		/// </summary>
		public bool IsEnabled => DatabaseLoaded || ApiEnabled;

		/// <summary>
		/// Initialises the proxy detector from the server configuration.
		/// </summary>
		/// <param name="databasePath">Path to an IP2Proxy BIN database. Empty to disable database lookups.</param>
		/// <param name="useApi">Whether to query the IP2Location.io API.</param>
		/// <param name="apiKey">IP2Location.io API key. Empty to use keyless lookups.</param>
		public ProxyDetector(string databasePath, bool useApi, string apiKey)
		{
			ApiEnabled = useApi;
			_client = new HttpClient { Timeout = ApiTimeout };

			if (!String.IsNullOrWhiteSpace(apiKey))
				_client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey.Trim());

			if (!String.IsNullOrWhiteSpace(databasePath))
			{
				if (!File.Exists(databasePath))
				{
					TShock.Log.ConsoleError(GetString("IP2Proxy database '{0}' was not found. Database proxy detection is disabled.", databasePath));
					return;
				}

				try
				{
					var database = new Component();
					if (database.Open(databasePath, Component.IOModes.IP2PROXY_MEMORY_MAPPED) == 0)
					{
						_database = database;
						TShock.Log.ConsoleInfo(GetString("Loaded IP2Proxy database '{0}' ({1}).", databasePath, database.GetDatabaseVersion()));
					}
					else
					{
						TShock.Log.ConsoleError(GetString("Could not open IP2Proxy database '{0}'. Database proxy detection is disabled.", databasePath));
					}
				}
				catch (Exception ex)
				{
					TShock.Log.ConsoleError(GetString("Could not open IP2Proxy database '{0}': {1}. Database proxy detection is disabled.", databasePath, ex.Message));
				}
			}
		}

		/// <summary>
		/// Checks whether an IP address is a public proxy, a web proxy or a Tor exit node.
		/// </summary>
		/// <param name="ip">IP address to check.</param>
		/// <returns>True if the address is detected as a proxy. False if it is not, or if the lookup failed.</returns>
		public bool IsProxy(string ip)
		{
			if (!IsEnabled || String.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip, out var address))
				return false;

			if (IPAddress.IsLoopback(address) || IsPrivate(address))
				return false;

			if (DatabaseLoaded && IsProxyInDatabase(ip))
				return true;

			if (ApiEnabled)
				return IsProxyFromApi(ip);

			return false;
		}

		private bool IsProxyInDatabase(string ip)
		{
			lock (_databaseLock)
			{
				if (_database == null)
					return false;

				try
				{
					var result = _database.GetAll(ip);
					if (result.Is_Proxy != 1)
						return false;

					// PX1 databases do not store the proxy type. Every listed address counts as a proxy.
					// Other packages store it, so only PUB, WEB and TOR are matched there.
					if (String.IsNullOrEmpty(result.Proxy_Type) || result.Proxy_Type == "NOT SUPPORTED" || result.Proxy_Type == "-")
						return true;

					return IsProxyType(result.Proxy_Type);
				}
				catch (Exception ex)
				{
					TShock.Log.Warn(GetString("IP2Proxy database lookup failed for {0}: {1}", ip, ex.Message));
					return false;
				}
			}
		}

		private bool IsProxyFromApi(string ip)
		{
			lock (_cacheLock)
			{
				if (_cache.TryGetValue(ip, out var cached) && cached.Expires > DateTime.UtcNow)
					return cached.IsProxy;
			}

			bool isProxy;
			try
			{
				var url = ApiUrl + "?format=json&ip=" + Uri.EscapeDataString(ip);
				using (var request = new HttpRequestMessage(HttpMethod.Get, url))
				using (var response = _client.Send(request))
				{
					var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
					if (!response.IsSuccessStatusCode)
					{
						LogApiFailure(GetString("HTTP {0}", (int)response.StatusCode));
						return false;
					}

					var parsed = ParseApiResponse(json, out isProxy);
					if (!parsed)
					{
						LogApiFailure(GetString("unexpected response"));
						return false;
					}
				}
			}
			catch (Exception ex)
			{
				LogApiFailure(ex.Message);
				return false;
			}

			lock (_cacheLock)
			{
				if (_cache.Count >= MaxCacheEntries)
					_cache.Clear();
				_cache[ip] = new CacheEntry { IsProxy = isProxy, Expires = DateTime.UtcNow + CacheDuration };
			}
			return isProxy;
		}

		/// <summary>
		/// Reads the proxy result from an IP2Location.io API response.
		/// </summary>
		/// <param name="json">Response body.</param>
		/// <param name="isProxy">Set to true if the address is a public proxy, a web proxy or a Tor exit node.</param>
		/// <returns>True if the response contained a proxy result.</returns>
		public static bool ParseApiResponse(string json, out bool isProxy)
		{
			isProxy = false;
			if (String.IsNullOrWhiteSpace(json))
				return false;

			JObject obj;
			try
			{
				obj = JObject.Parse(json);
			}
			catch (Exception)
			{
				return false;
			}

			if (obj["error"] != null)
				return false;

			var proxyType = obj["proxy"]?["proxy_type"]?.ToString();
			if (!String.IsNullOrEmpty(proxyType) && proxyType != "-")
			{
				isProxy = IsProxyType(proxyType);
				return true;
			}

			var flag = obj["is_proxy"];
			if (flag == null || flag.Type != JTokenType.Boolean)
				return false;

			isProxy = flag.Value<bool>();
			return true;
		}

		/// <summary>
		/// Checks whether a proxy type is a public proxy, a web proxy or a Tor exit node.
		/// </summary>
		/// <param name="proxyType">Proxy type code.</param>
		/// <returns>True for PUB, WEB and TOR.</returns>
		public static bool IsProxyType(string proxyType)
		{
			if (String.IsNullOrEmpty(proxyType))
				return false;

			switch (proxyType.Trim().ToUpperInvariant())
			{
				case "PUB":
				case "WEB":
				case "TOR":
					return true;
				default:
					return false;
			}
		}

		private static bool IsPrivate(IPAddress address)
		{
			if (address.AddressFamily == AddressFamily.InterNetwork)
			{
				var b = address.GetAddressBytes();
				return b[0] == 10
					|| (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
					|| (b[0] == 192 && b[1] == 168)
					|| (b[0] == 169 && b[1] == 254)
					|| b[0] == 0;
			}

			if (address.AddressFamily == AddressFamily.InterNetworkV6)
				return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal;

			return false;
		}

		private void LogApiFailure(string reason)
		{
			// Log the first failure only, so a network problem does not flood the log on every connection.
			if (_apiFailureLogged)
				return;
			_apiFailureLogged = true;
			TShock.Log.ConsoleError(GetString("IP2Location.io proxy lookup failed: {0}. Players are allowed to join when a lookup fails.", reason));
		}

		/// <summary>
		/// Releases the IP2Proxy database and the HTTP client.
		/// </summary>
		public void Dispose()
		{
			lock (_databaseLock)
			{
				if (_database != null)
				{
					_database.Close();
					_database = null;
				}
			}
			_client.Dispose();
		}
	}
}
