# RokuEcpClient

An independent MIT-licensed .NET client for Roku External Control Protocol (ECP). Targets .NET Framework 4.7.2 and .NET 10. Control uses the local network directly, and callers own any background polling.

Install the [NuGet package](https://www.nuget.org/packages/RokuEcpClient).

```csharp
using Roku.Ecp;

using var roku = new RokuEcpClient ("roku.lan");
var device = await roku.GetIdentityAsync (CancellationToken.None);
var apps = await roku.GetAppsAsync (CancellationToken.None);
await roku.SendKeyAsync (RokuKeyAction.Press, "Right", CancellationToken.None);
```

Pass a host name or IP address. The client connects directly to HTTP port 8060. Use a trusted LAN and reuse the client. A successful identity query alone does not establish permission to send commands. Check the device's mobile app network access setting if control returns HTTP 403.

The client supports active app, playback, device information, application listing, launch, deep links, literal text, key down/up/press and device-description matching. Callers own scheduling, retries, key release and playback policy. Timeline values are milliseconds. A value of -1 means unknown. Only ConfirmedNonLive establishes that a stream is non-live.

## Build

Use the .NET 10 SDK on Windows with .NET Framework 4.7.2 support.

```powershell
dotnet restore --locked-mode
dotnet test -c Release --no-restore
dotnet pack src/RokuEcpClient -c Release --no-build -o artifacts
```

Tests use an in-memory HTTP handler. See the [API documentation](https://oznetmaster.github.io/RokuEcpClient/), [changelog](CHANGELOG.md), and [attributions](ATTRIBUTIONS.md) for API details, release history and protocol references.
