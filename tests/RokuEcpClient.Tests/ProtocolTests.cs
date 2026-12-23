// Copyright (c) 2026 Neil Colvin. Licensed under the MIT License. See LICENSE.
using System.Net;
using System.Net.Http;

using NUnit.Framework;

namespace Roku.Ecp.Tests;

[TestFixture]
public sealed class ProtocolTests
	{
	private static async Task Reject<T> (Func<Task> operation, string name) where T : Exception
		{
		try
			{
			await operation ();
			}
		catch (T)
			{
			return;
			}

		Assert.Fail (name);
		}

	[Test]
	public async Task ProtocolRoundTrips ()
		{
		var mock = new FakeHttp ();
		using var client = new RokuEcpClient ("example.invalid", mock);
		var ct = CancellationToken.None;
		mock.Xml = "<device-info><model-name>Express</model-name><power-mode>PowerOn</power-mode><software-version>15</software-version><software-build>333</software-build><serial-number>ABC</serial-number><supports-find-remote>true</supports-find-remote></device-info>";
		var device = await client.GetIdentityAsync (ct);
		Assert.That (device.Serial == "ABC" && device.Model == "Express" && device.Firmware == "15 333" && device.FindRemote && mock.Last == "GET /query/device-info", Is.True, "identity and find remote");
		mock.Xml = "<device-info><model-name>Old</model-name></device-info>";
		Assert.That (!(await client.GetIdentityAsync (ct)).FindRemote, Is.True, "absent capability");
		mock.Xml = "<apps><app id='12'>One</app><app id='?'>Bad</app><app id='22'> </app></apps>";
		Assert.That ((await client.GetAppsAsync (ct)).Single ().Id == "12", Is.True, "app filter");
		mock.Xml = "<player state='PLAY'><position>123 ms</position><duration>456</duration><is_live>true</is_live><plugin id='12'/></player>";
		Assert.That ((await client.GetPlaybackAsync (ct)) == new RokuPlayback ("play", 123, 456, true, "12") && mock.Last == "GET /query/media-player", Is.True, "live and playback");
		mock.Xml = "<player state='pause'><position>-5</position></player>";
		Assert.That ((await client.GetPlaybackAsync (ct)) == new RokuPlayback ("pause", -1, -1, false, ""), Is.True, "unknown times");
		foreach (var xml in new[] { "<player state='close'/>", "<player state='stop'/>", "<player state='play' error='true'/>" })
			{
			mock.Xml = xml;
			Assert.That ((await client.GetPlaybackAsync (ct)) == RokuPlayback.Empty, Is.True, xml);
			}

		mock.Xml = "<unexpected/>";
		await Reject<InvalidDataException> (() => client.GetPlaybackAsync (ct), "unexpected root");
		mock.Xml = "<player>";
		await Reject<System.Xml.XmlException> (() => client.GetPlaybackAsync (ct), "malformed XML");
		mock.Log.Clear ();
		foreach (var action in new[] { RokuKeyAction.Down, RokuKeyAction.Up, RokuKeyAction.Press })
			{
			await client.SendKeyAsync (action, "Search", ct);
			}

		Assert.That (string.Join (",", mock.Log) == "POST /keydown/Search,POST /keyup/Search,POST /keypress/Search", Is.True, "press hold release");
		mock.Log.Clear ();
		await client.TypeAsync ("A /\U0001F600", ct);
		Assert.That (string.Join (",", mock.Log) == "POST /keypress/Lit_A,POST /keypress/Lit_%20,POST /keypress/Lit_%2F,POST /keypress/Lit_%F0%9F%98%80", Is.True, "Unicode and escaping " + string.Join (",", mock.Log));
		await Reject<ArgumentException> (() => client.TypeAsync ("hello\n", ct), "controls");
		await Reject<ArgumentException> (() => client.TypeAsync ("hello\uD800", ct), "unpaired surrogate");
		await Reject<ArgumentException> (() => client.TypeAsync (new string ('a', 129), ct), "oversize");
		Assert.That (mock.Log.Count == 4, Is.True, "no partial sends");
		await client.LaunchContentAsync ("12", "a/b ?&", "movie", ct);
		Assert.That (mock.Last == "POST /launch/12?contentId=a%2Fb%20%3F%26&mediaType=movie", Is.True, "deep link");
		await Reject<ArgumentException> (() => client.LaunchContentAsync ("../x", "1", "movie", ct), "invalid id");
		mock.Status = HttpStatusCode.Forbidden;
		try
			{
			await client.LaunchContentAsync ("12", "private", "movie", ct);
			throw new Exception ("HTTP error ignored");
			}
		catch (RokuEcpException ex)
			{
			Assert.That (!ex.Message.Contains ("private") && ex.Status == mock.Status, Is.True, "HTTP error redaction");
			}

		mock.Wait = true;
		using var stop = new CancellationTokenSource (50);
		await Reject<OperationCanceledException> (() => client.GetPlaybackAsync (stop.Token), "cancellation");
		mock.Wait = false;
		mock.Status = HttpStatusCode.OK;
		mock.Xml = "<root xmlns='urn:schemas-upnp-org:device-1-0'><device><deviceType>urn:roku-com:device:player:1-0</deviceType><serialNumber>ABC</serialNumber></device></root>";
		Assert.That (await client.HasMatchingDescriptionAsync ("abc", ct) && mock.Last == "GET /", Is.True, "match configured serial");
		Assert.That (!await client.HasMatchingDescriptionAsync ("absent", ct), Is.True, "wrong serial rejected");
		Assert.That (!await client.HasMatchingDescriptionAsync ("", ct), Is.True, "no serial rejected");
		mock.Xml = mock.Xml.Replace ("roku-com:device:player", "test:device:player");
		Assert.That (!await client.HasMatchingDescriptionAsync ("ABC", ct), Is.True, "wrong device type rejected");
		}

	[TestCase ("")]
	[TestCase ("bad/path")]
	[TestCase ("http://example.invalid")]
	[TestCase ("example.invalid:9999")]
	public void RejectEndpoint (string host)
		{
		Assert.Throws<ArgumentException> (() => new RokuEcpClient (host));
		}

	[Test]
	public async Task ActiveAppAndLaunch ()
		{
		var mock = new FakeHttp { Xml = "<active-app><app id='12'>Example</app></active-app>" };
		using var client = new RokuEcpClient ("example.invalid", mock);
		var active = await client.GetActiveAppAsync (default);
		Assert.That (active?.Name, Is.EqualTo ("Example"));
		Assert.That (active?.Id, Is.EqualTo ("12"));
		mock.Xml = "<active-app/>";
		Assert.That (await client.GetActiveAppAsync (default), Is.Null);
		await client.LaunchAsync ("12", default);
		Assert.That (mock.Last, Is.EqualTo ("POST /launch/12"));
		}

	[TestCase ("true", true, false)]
	[TestCase ("false", false, true)]
	[TestCase ("", false, false)]
	public async Task LiveEvidence (string value, bool live, bool nonLive)
		{
		var mock = new FakeHttp { Xml = $"<player state='play'><is_live>{value}</is_live></player>" };
		using var client = new RokuEcpClient ("example.invalid", mock);
		var status = await client.GetPlaybackAsync (default);
		Assert.That (status.Live, Is.EqualTo (live));
		Assert.That (status.ConfirmedNonLive, Is.EqualTo (nonLive));
		}

	[Test]
	public async Task RejectDtdAndInvalidKeys ()
		{
		var mock = new FakeHttp { Xml = "<!DOCTYPE apps [<!ENTITY x 'bad'>]><apps>&x;</apps>" };
		using var client = new RokuEcpClient ("example.invalid", mock);
		await Reject<System.Xml.XmlException> (() => client.GetAppsAsync (default), "DTD");
		await Reject<ArgumentException> (() => client.SendKeyAsync (RokuKeyAction.Press, "..", default), "path");
		await Reject<ArgumentException> (() => client.LaunchAsync ("../12", default), "id");
		Assert.That (mock.Log.Count, Is.EqualTo (1));
		}
	}

internal sealed class FakeHttp : HttpMessageHandler
	{
	public List<string> Log = new ();
	public string Xml = "<apps/>";

	public string Last => Log.Last ();

	public HttpStatusCode Status = HttpStatusCode.OK;
	public bool Wait;

	protected override async Task<HttpResponseMessage> SendAsync (HttpRequestMessage req, CancellationToken token)
		{
		if (req.RequestUri!.Host != "example.invalid" || req.RequestUri.Port != 8060)
			{
			throw new Exception ("target");
			}

		if (Wait)
			{
			await Task.Delay (-1, token);
			}

		Log.Add (req.Method + " " + req.RequestUri.PathAndQuery);
		return new HttpResponseMessage (Status) { Content = new StringContent (Xml) };
		}
	}