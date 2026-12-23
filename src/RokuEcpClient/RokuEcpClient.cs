// Copyright (c) 2026 Neil Colvin. Licensed under the MIT License. See LICENSE.
using System.Net;
using System.Net.Http;
using System.Xml;
using System.Xml.Linq;

namespace Roku.Ecp;

/// <summary>An asynchronous local Roku client on port 8060. Reuse one client per device.</summary>
public sealed class RokuEcpClient : IDisposable
	{
	private readonly HttpClient _http;
	private static readonly XmlReaderSettings _xmlSettings = new ()
		{
		DtdProcessing = DtdProcessing.Prohibit,
		XmlResolver = null,
		MaxCharactersInDocument = 256 * 1024
		};

	/// <summary>Creates a client for a host or IP address. The client owns the optional handler and disposes it.</summary>
	/// <param name="host">The host name or IP address of the Roku device.</param>
	/// <param name="handler">An optional HTTP handler owned by this client.</param>
	public RokuEcpClient (string host, HttpMessageHandler? handler = null)
		{
		if (string.IsNullOrWhiteSpace (host) || Uri.CheckHostName (host) == UriHostNameType.Unknown)
			{
			throw new ArgumentException ("Enter a host name or IP address without a port or path.", nameof (host));
			}

		_http = new HttpClient (handler ?? new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
			{
			BaseAddress = new UriBuilder (Uri.UriSchemeHttp, host, 8060).Uri,
			Timeout = TimeSpan.FromSeconds (4),
			MaxResponseContentBufferSize = 256 * 1024
			};
		_http.DefaultRequestHeaders.ExpectContinue = false;
		}

	/// <summary>Reads identity and advertised control capabilities.</summary>
	/// <param name="token">A token to cancel the request.</param>
	/// <returns>The device identity and advertised capabilities.</returns>
	public async Task<RokuIdentity> GetIdentityAsync (CancellationToken token)
		{
		var root = await QueryAsync ("query/device-info", "device-info", token).ConfigureAwait (false);
		var model = (string?)root.Element ("model-name");
		if (model is null || string.IsNullOrWhiteSpace (model))
			{
			throw new InvalidDataException ("The ECP response did not identify a Roku model.");
			}

		return new RokuIdentity (model, (string?)root.Element ("power-mode"),
			 (string?)root.Element ("serial-number") ?? "",
			 string.Join (" ", new[] { (string?)root.Element ("software-version"), (string?)root.Element ("software-build") }
				  .Where (x => !string.IsNullOrWhiteSpace (x))),
			 bool.TryParse ((string?)root.Element ("supports-find-remote"), out var supported) && supported);
		}

	/// <summary>Reads the active application or null when absent.</summary>
	/// <param name="token">A token to cancel the request.</param>
	/// <returns>The active application, or null when no application is reported.</returns>
	public async Task<RokuApp?> GetActiveAppAsync (CancellationToken token)
		{
		var root = await QueryAsync ("query/active-app", "active-app", token).ConfigureAwait (false);
		var element = root.Element ("app");
		return element is null ? null : new RokuApp ((string?)element.Attribute ("id") ?? "", element.Value);
		}

	/// <summary>Reads the current media player state and timeline.</summary>
	/// <param name="token">A token to cancel the request.</param>
	/// <returns>The reported playback state and timeline.</returns>
	public async Task<RokuPlayback> GetPlaybackAsync (CancellationToken token)
		{
		var player = await QueryAsync ("query/media-player", "player", token).ConfigureAwait (false);
		return RokuPlayback.From (player);
		}

	/// <summary>Lists installed applications with valid IDs and names.</summary>
	/// <param name="token">A token to cancel the request.</param>
	/// <returns>The installed applications with usable identifiers.</returns>
	public async Task<IReadOnlyList<RokuApp>> GetAppsAsync (CancellationToken token)
		{
		var root = await QueryAsync ("query/apps", "apps", token).ConfigureAwait (false);
		return root.Elements ("app")
			 .Select (app => new RokuApp ((string?)app.Attribute ("id") ?? "", app.Value))
			 .Where (app => IsApplicationId (app.Id) && !string.IsNullOrWhiteSpace (app.Name))
			 .ToArray ();
		}

	/// <summary>Sends one key event. Pair each key down with a key up.</summary>
	/// <param name="action">The key action to send.</param>
	/// <param name="key">The Roku ECP key name.</param>
	/// <param name="token">A token to cancel the request.</param>
	/// <returns>A task that completes when the HTTP command succeeds.</returns>
	public Task SendKeyAsync (RokuKeyAction action, string key, CancellationToken token)
		{
		if (string.IsNullOrWhiteSpace (key) || key is "." or ".." || key.Any (char.IsControl))
			{
			throw new ArgumentException ("Enter a Roku key name.", nameof (key));
			}

		string segment = action switch
			{
				RokuKeyAction.Press => "keypress",
				RokuKeyAction.Down => "keydown",
				RokuKeyAction.Up => "keyup",
				_ => throw new ArgumentOutOfRangeException (nameof (action))
				};
		return PostAsync (segment + "/" + Uri.EscapeDataString (key), token);
		}

	/// <summary>Launches an installed app by identifier.</summary>
	/// <param name="appId">The application's ECP identifier.</param>
	/// <param name="token">A token to cancel the request.</param>
	/// <returns>A task that completes when the HTTP command succeeds.</returns>
	public Task LaunchAsync (string appId, CancellationToken token)
		{
		if (!IsApplicationId (appId))
			{
			throw new ArgumentException ("Enter a Roku application ID.", nameof (appId));
			}

		return PostAsync ("launch/" + appId, token);
		}

	/// <summary>Launches a content deep link in the given application.</summary>
	/// <param name="appId">The application's ECP identifier.</param>
	/// <param name="contentId">The application-defined content identifier.</param>
	/// <param name="mediaType">The application-defined media type.</param>
	/// <param name="token">A token to cancel the request.</param>
	/// <returns>A task that completes when the HTTP command succeeds.</returns>
	public Task LaunchContentAsync (string appId, string contentId, string mediaType, CancellationToken token)
		{
		if (!IsApplicationId (appId) || string.IsNullOrWhiteSpace (contentId) || contentId.Length > 512
			 || contentId.Any (char.IsControl) || !IsApplicationId (mediaType))
			{
			throw new ArgumentException ("Invalid deep link.");
			}

		return PostAsync ("launch/" + appId + "?contentId=" + Uri.EscapeDataString (contentId) +
			 "&mediaType=" + mediaType, token);
		}

	/// <summary>Validates the entire text and sends one literal event per Unicode scalar in order.</summary>
	/// <param name="text">Up to 128 printable characters, encoded as UTF-16.</param>
	/// <param name="token">A token to cancel the remaining requests.</param>
	/// <returns>A task that completes when all literal events have been sent successfully.</returns>
	public async Task TypeAsync (string text, CancellationToken token)
		{
		if (string.IsNullOrEmpty (text) || text.Length > 128 || text.Any (char.IsControl))
			{
			throw new ArgumentException ("Enter up to 128 printable characters.");
			}
		// Validate the entire string before sending anything. Keep surrogate pairs together.
		_ = new System.Text.UTF8Encoding (false, true).GetByteCount (text);
		for (int i = 0; i < text.Length;)
			{
			int n = char.IsHighSurrogate (text[i]) ? 2 : 1;
			await SendKeyAsync (RokuKeyAction.Press, "Lit_" + text.Substring (i, n), token).ConfigureAwait (false);
			i += n;
			}
		}

	/// <summary>Checks supported application identifier syntax.</summary>
	/// <param name="value">The candidate identifier.</param>
	/// <returns>True when the identifier uses the supported syntax.</returns>
	public static bool IsApplicationId (string? value) => value is { Length: > 0 and <= 32 } &&
		 value.All (c => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '-');

	// Query only the configured ECP endpoint, never a URL supplied by a device.
	/// <summary>Compares the configured device description with an expected serial number.</summary>
	/// <param name="expected">The expected device serial number.</param>
	/// <param name="token">A token to cancel the request.</param>
	/// <returns>True when the device description identifies a Roku player with the expected serial number.</returns>
	public async Task<bool> HasMatchingDescriptionAsync (string expected, CancellationToken token)
		{
		if (string.IsNullOrWhiteSpace (expected))
			{
			return false;
			}

		using var deadline = CancellationTokenSource.CreateLinkedTokenSource (token);
		deadline.CancelAfter (TimeSpan.FromSeconds (2));
		using var request = new HttpRequestMessage (HttpMethod.Get, "/");
		request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
		using var response = await _http.SendAsync (request, deadline.Token).ConfigureAwait (false);
		if (response.StatusCode != HttpStatusCode.OK || response.Headers.Age > TimeSpan.Zero)
			{
			return false;
			}

		var root = await ReadDocumentAsync (response, "root").ConfigureAwait (false);
		deadline.Token.ThrowIfCancellationRequested ();
		XNamespace ns = "urn:schemas-upnp-org:device-1-0";
		var device = root.Element (ns + "device");
		return root.Name == ns + "root" && device != null &&
			 ((string?)device.Element (ns + "deviceType"))?.StartsWith ("urn:roku-com:device:player:", StringComparison.OrdinalIgnoreCase) == true &&
			 string.Equals (expected, ((string?)device.Element (ns + "serialNumber"))?.Trim (), StringComparison.OrdinalIgnoreCase);
		}

	private async Task<XElement> QueryAsync (string path, string expected, CancellationToken token)
		{
		using var response = await _http.GetAsync (path, token).ConfigureAwait (false);
		RequireSuccess (response, path);
		return await ReadDocumentAsync (response, expected).ConfigureAwait (false);
		}

	private static async Task<XElement> ReadDocumentAsync (HttpResponseMessage response, string expected)
		{
		using var responseStream = await response.Content.ReadAsStreamAsync ().ConfigureAwait (false);
		using var reader = XmlReader.Create (responseStream, _xmlSettings);
		var root = XDocument.Load (reader).Root;
		if (root?.Name.LocalName != expected)
			{
			throw new InvalidDataException ("The Roku returned an unexpected ECP document.");
			}

		return root;
		}

	private async Task PostAsync (string path, CancellationToken token)
		{
		using var content = new ByteArrayContent (Array.Empty<byte> ());
		using var response = await _http.PostAsync (path, content, token).ConfigureAwait (false);
		RequireSuccess (response, path.Split ('/')[0]);
		}

	private static void RequireSuccess (HttpResponseMessage response, string path)
		{
		if (!response.IsSuccessStatusCode)
			{
			throw new RokuEcpException (response.StatusCode, path);
			}
		}

	/// <summary>Cancels pending requests and releases HTTP resources.</summary>
	public void Dispose () => _http.Dispose ();
	}

/// <summary>A Roku remote key action.</summary>
public enum RokuKeyAction
	{
	/// <summary>Press and release.</summary>
	Press,
	/// <summary>Hold a key.</summary>
	Down,
	/// <summary>Release a key.</summary>
	Up
	}

/// <summary>Device identity and supported features.</summary>
/// <param name="model">The reported model name.</param>
/// <param name="powerMode">The reported power mode, if available.</param>
/// <param name="serial">The reported serial number.</param>
/// <param name="firmware">The reported software version and build.</param>
/// <param name="findRemote">Whether remote finder is advertised.</param>
public sealed class RokuIdentity (string model, string? powerMode, string serial, string firmware, bool findRemote)
	{
	/// <summary>Model name.</summary>
	/// <value>The reported model name.</value>
	public string Model
		{
		get;
		} = model;

	/// <summary>Reported power mode, if available.</summary>
	/// <value>The reported power mode, or null when unavailable.</value>
	public string? PowerMode
		{
		get;
		} = powerMode;

	/// <summary>Device serial number or an empty string.</summary>
	/// <value>The reported serial number, or an empty string.</value>
	public string Serial
		{
		get;
		} = serial;

	/// <summary>Software version and build when available.</summary>
	/// <value>The reported software version and build.</value>
	public string Firmware
		{
		get;
		} = firmware;

	/// <summary>Whether remote finder is advertised.</summary>
	/// <value>True when remote finder is advertised.</value>
	public bool FindRemote
		{
		get;
		} = findRemote;
	}

/// <summary>Media state and plugin ID. Position and Duration are milliseconds, or -1 if unknown.</summary>
/// <param name="State">The reported playback state.</param>
/// <param name="Position">The playback position in milliseconds, or -1 if unknown.</param>
/// <param name="Duration">The media duration in milliseconds, or -1 if unknown.</param>
/// <param name="Live">Whether the device reports live playback.</param>
/// <param name="App">The reported plugin or application identifier.</param>
public sealed record RokuPlayback (string State, long Position, long Duration, bool Live, string App)
	{
	/// <summary>The reported playback state.</summary>
	/// <value>The reported playback state, or an empty string if unknown.</value>
	public string State
		{
		get;
		init;
		} = State;

	/// <summary>The reported playback position.</summary>
	/// <value>The playback position in milliseconds, or -1 if unknown.</value>
	public long Position
		{
		get;
		init;
		} = Position;

	/// <summary>The reported media duration.</summary>
	/// <value>The media duration in milliseconds, or -1 if unknown.</value>
	public long Duration
		{
		get;
		init;
		} = Duration;

	/// <summary>Whether the device reports live playback.</summary>
	/// <value>True when live playback is reported.</value>
	public bool Live
		{
		get;
		init;
		} = Live;

	/// <summary>The reported plugin or application identifier.</summary>
	/// <value>The reported plugin identifier, or an empty string if absent.</value>
	public string App
		{
		get;
		init;
		} = App;

	/// <summary>True only when the device explicitly reports non-live playback.</summary>
	/// <value>True when playback was explicitly reported as non-live.</value>
	public bool ConfirmedNonLive
		{
		get;
		init;
		}

	/// <summary>No active media or timeline.</summary>
	/// <value>The empty playback state with unknown timeline values.</value>
	public static RokuPlayback Empty
		{
		get;
		} = new ("", -1, -1, false, "");

	/// <summary>Parses the media-player element, preserving unknown live status.</summary>
	/// <param name="xml">The media-player response element.</param>
	/// <returns>The parsed playback state or the empty state for inactive media.</returns>
	public static RokuPlayback From (XElement xml)
		{
		string state = ((string?)xml.Attribute ("state") ?? "").Trim ().ToLowerInvariant ();
		if ((string?)xml.Attribute ("error") == "true" || state is "" or "none" or "close" or "stop")
			{
			return Empty;
			}

		long Ms (string name)
			{
			string text = xml.Element (name)?.Value.Trim () ?? "";
			if (text.EndsWith (" ms", StringComparison.OrdinalIgnoreCase))
				{
				text = text.Substring (0, text.Length - 3);
				}

			return long.TryParse (text, System.Globalization.NumberStyles.None,
				 System.Globalization.CultureInfo.InvariantCulture, out var ms) ? ms : -1;
			}

		return new (state, Ms ("position"), Ms ("duration"), (string?)xml.Element ("is_live") == "true",
			 (string?)xml.Element ("plugin")?.Attribute ("id") ?? "")
			{
			ConfirmedNonLive = (string?)xml.Element ("is_live") == "false"
			};
		}
	}

/// <summary>An installed or active application.</summary>
/// <param name="id">The application identifier.</param>
/// <param name="name">The application display name.</param>
public sealed class RokuApp (string id, string name)
	{
	/// <summary>Application identifier.</summary>
	/// <value>The application identifier.</value>
	public string Id
		{
		get;
		} = id;

	/// <summary>Application display name.</summary>
	/// <value>The application display name.</value>
	public string Name
		{
		get;
		} = name;
	}

/// <summary>A failed ECP request. The client omits private key text and content IDs from error messages.</summary>
/// <param name="status">The HTTP response status.</param>
/// <param name="path">A request operation label safe to include in the error message.</param>
public sealed class RokuEcpException (HttpStatusCode status, string path)
	 : IOException ($"Roku returned HTTP {(int)status} for {path}.")
	{
	/// <summary>HTTP response status.</summary>
	/// <value>The HTTP status returned by the Roku device.</value>
	public HttpStatusCode Status
		{
		get;
		} = status;
	}