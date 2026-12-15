using Melon.LocalClasses;
using Melon.LocalClasses.Networking;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MelonWebApi.Middleware;

namespace MelonWebApi.Controllers;

/// <summary>How clients find this server again: which server it is, and every address it can be reached at.</summary>
[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ConnectionController : ControllerBase
{
    /// <summary>
    /// Which Melon server this is, before signing in. Apps try several saved addresses at once and keep the first one where
    /// the id matches (and the HTTPS certificate matches the fingerprint they pinned).
    /// </summary>
    /// <remarks>
    /// - **httpsPort**: Automatic mode's HTTPS port, so an app that reached the plain HTTP port can move over.
    /// - **plainHttp**: whether the API is served over plain HTTP too, to this caller: from outside the home network (or the
    ///   server's tailnet) it's always false. When false, the HTTP port answers only this endpoint.
    /// - **nextFingerprint** / **nextFingerprintFrom**: during a certificate upgrade, the fingerprint served from that date on.
    ///   Only sent over HTTPS: pin it alongside the current one only when this connection's certificate matched your pin.
    /// </remarks>
    [AllowAnonymous]
    [HttpGet("api/server/identity")]
    public IActionResult Identity()
    {
        var s = StateManager.MelonSettings;
        bool automatic = RemoteAccessService.Automatic;
        bool https = Request.IsHttps;
        return Ok(new
        {
            id = NetworkIdentity.ServerId,
            name = LocalBroadcast.NameFor(s.BroadcastName),
            version = StateManager.Version,
            fingerprint = RemoteAccessService.Fingerprint(),
            httpsPort = automatic ? s.HttpsPort : (int?)null,
            plainHttp = NetworkGate.PlainHttpAllowed(HttpContext.Connection.RemoteIpAddress),
            nextFingerprint = automatic && https ? NetworkIdentity.NextFingerprint : null,
            nextFingerprintFrom = automatic && https ? NetworkIdentity.NextFingerprintFromUtc : null,
        });
    }

    /// <summary>
    /// The server's addresses (home network, public, Tailscale, reverse proxy), its certificate fingerprint, Pkarr key and
    /// Remote Access status. Signed-in users only: it includes the home's public address. Read-only: Remote Access is
    /// changed only from MelonGUI or MelonCLI on the server.
    /// </summary>
    [Authorize(Roles = "Admin,User,Pass")]
    [HttpGet("api/server/connection")]
    public IActionResult Connection()
    {
        var info = RemoteAccessService.Connection();
        // The next fingerprint is only worth pinning when it arrives over a pinned connection.
        return Ok(Request.IsHttps ? info : info with { NextFingerprint = null, NextFingerprintFromUtc = null });
    }
}
