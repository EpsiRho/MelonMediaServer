using System.Security.Claims;
using Melon.LocalClasses;
using Melon.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace MelonWebApi.Controllers
{
    public sealed class PartyCreateRequest { public string Name { get; set; } }
    public sealed class PartyIdRequest { public string Id { get; set; } }
    public sealed class PartyUpdateRequest { public string Id { get; set; } public string Name { get; set; } public PartyPerms DefaultPerms { get; set; } public bool? Discoverable { get; set; } }
    public sealed class PartyRepeatRequest { public string Id { get; set; } public string Mode { get; set; } }
    public sealed class PartyMemberRequest { public string Id { get; set; } public string UserId { get; set; } public PartyPerms Perms { get; set; } }
    public sealed class PartyAddRequest { public string Id { get; set; } public List<string> TrackIds { get; set; } public bool Next { get; set; } }
    public sealed class PartyEntryRequest { public string Id { get; set; } public string EntryId { get; set; } public int To { get; set; } }
    public sealed class PartyControlRequest { public string Id { get; set; } public string Action { get; set; } public double? PositionMs { get; set; } public string EntryId { get; set; } }
    public sealed class PartyJoinRequest { public string Code { get; set; } public string Name { get; set; } public string PartyId { get; set; } }
    public sealed class PartyPollRequest { public string RequestId { get; set; } public string Secret { get; set; } }
    public sealed class PartyDecideRequest { public string Id { get; set; } public string RequestId { get; set; } public bool Approve { get; set; } = true; }

    /// <summary>
    /// Listening Parties ("listening-party"): one song list everybody in the party plays together. Changes come back
    /// on the stream socket as "PARTY STATE:{party}" (and "PARTY REQUEST:{request}" to the host, "PARTY ENDED:{id}").
    /// A player is in sync when it plays <c>tracks[index]</c> at <c>positionMs + (now − anchorUtc)</c> while
    /// <c>playing</c>, using <c>serverNowUtc</c> to allow for the difference between its clock and the server's.
    /// </summary>
    [ApiController]
    [Route("api/party")]
    public class PartyController : ControllerBase
    {
        private string UserId => User.FindFirstValue(ClaimTypes.UserData);
        private string Username => User.Identity?.Name ?? "";
        private string Address => HttpContext.Connection.RemoteIpAddress?.ToString();
        private string SessionId => User.FindFirstValue(AuthSessions.SessionClaim);

        private IActionResult Run(Func<IActionResult> f)
        {
            try { return f(); }
            catch (PartyManager.PartyException ex) { return StatusCode(ex.Status, ex.Message); }
        }
        private IActionResult Done(string id) => Ok(PartyManager.View(PartyManager.Get(id, UserId), UserId));

        /// <summary>Starts a party hosted by the caller. Guests (Pass) can't host.</summary>
        [Authorize(Roles = "Admin,User")]
        [HttpPost("create")]
        public IActionResult Create([FromBody] PartyCreateRequest body) =>
            Run(() => { var p = PartyManager.Create(UserId, Username, body?.Name, SessionId); return Ok(PartyManager.View(p, UserId)); });

        /// <summary>
        /// The parties the caller is in. <c>here</c> says whether this device is in, or only another of theirs (then
        /// <c>join-here</c> brings this one in too).
        /// </summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("mine")]
        public IActionResult Mine() => Ok(PartyManager.Mine(UserId).Select(p => PartyManager.View(p, UserId, SessionId ?? "")));

        /// <summary>This device joins a party the caller is already in on another device.</summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpPost("join-here")]
        public IActionResult JoinHere([FromBody] PartyIdRequest body) =>
            Run(() => Ok(PartyManager.View(PartyManager.JoinHere(body?.Id, UserId, SessionId), UserId, SessionId ?? "")));

        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("get")]
        public IActionResult Get(string id) => Run(() => { PartyManager.Seen(id, UserId, SessionId, Address); return Done(id); });

        /// <summary>A new invite (the old one stops working): <c>{code, link, expiresAt}</c>. Show <c>link</c> as a QR. Host only.</summary>
        [Authorize(Roles = "Admin,User")]
        [HttpPost("invite")]
        public IActionResult Invite([FromBody] PartyIdRequest body) => Run(() =>
        {
            var (code, expires) = PartyManager.Invite(body?.Id, UserId);
            string link = null;
            try { link = Melon.LocalClasses.Networking.RemoteAccessService.BuildLink("party", code); } catch (Exception) { }
            return Ok(new { code, link, expiresAt = expires });
        });

        /// <summary>
        /// The code to broadcast on the Wi-Fi (Bonjour <c>_melonparty._tcp</c>) while the party is shown to people nearby:
        /// <c>{code, link, expiresAt}</c>. Unlike invite it doesn't replace the host's QR, and any member (not guests) can ask.
        /// </summary>
        [Authorize(Roles = "Admin,User")]
        [HttpPost("broadcast-code")]
        public IActionResult BroadcastCode([FromBody] PartyIdRequest body) => Run(() =>
        {
            var (code, expires) = PartyManager.BroadcastCode(body?.Id, UserId);
            string link = null;
            try { link = Melon.LocalClasses.Networking.RemoteAccessService.BuildLink("party", code); } catch (Exception) { }
            return Ok(new { code, link, expiresAt = expires });
        });

        [Authorize(Roles = "Admin,User")]
        [HttpPost("update")]
        public IActionResult Update([FromBody] PartyUpdateRequest body) => Run(() => { PartyManager.Update(body?.Id, UserId, body?.Name, body?.DefaultPerms, body?.Discoverable); return Done(body.Id); });

        [Authorize(Roles = "Admin,User")]
        [HttpPost("perms")]
        public IActionResult Perms([FromBody] PartyMemberRequest body) => Run(() =>
        {
            if (body?.Perms == null) return BadRequest("perms is required.");
            PartyManager.SetPerms(body.Id, UserId, body.UserId, body.Perms);
            return Done(body.Id);
        });

        /// <summary>The host removes someone. A guest's Pass account is deleted.</summary>
        [Authorize(Roles = "Admin,User")]
        [HttpPost("kick")]
        public IActionResult Kick([FromBody] PartyMemberRequest body) => Run(() => { PartyManager.Remove(body?.Id, UserId, body?.UserId); return Ok(); });

        /// <summary>
        /// This device leaves. In on another device too: you stay in there. Otherwise you leave the party (a guest's Pass
        /// account goes with them). The host leaving hands the party to a member who can run playback, or ends it.
        /// </summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpPost("leave")]
        public IActionResult Leave([FromBody] PartyIdRequest body) => Run(() => { PartyManager.Remove(body?.Id, UserId, UserId, SessionId); return Ok(); });

        /// <summary>
        /// The server's clock, as fast as it can answer: <c>{serverNowUtc}</c>. Players time a few of these, keep the
        /// quickest round trip, and take the server's time as halfway through it, to line up with the party to a few ms.
        /// </summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpGet("clock")]
        public IActionResult Clock() => Ok(new { serverNowUtc = DateTime.UtcNow });

        /// <summary>Ends the party for everyone and deletes its guests' Pass accounts. Host only.</summary>
        [Authorize(Roles = "Admin,User")]
        [HttpPost("end")]
        public IActionResult End([FromBody] PartyIdRequest body) => Run(() => { PartyManager.End(body?.Id, UserId); return Ok(); });

        /// <summary>Adds songs to the end (or after the current one with next=true).</summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpPost("add")]
        public IActionResult Add([FromBody] PartyAddRequest body) => Run(() => { PartyManager.Add(body?.Id, UserId, body?.TrackIds ?? [], body?.Next ?? false); return Done(body.Id); });

        [Authorize(Roles = "Admin,User,Pass")]
        [HttpPost("remove")]
        public IActionResult Remove([FromBody] PartyEntryRequest body) => Run(() => { PartyManager.RemoveTrack(body?.Id, UserId, body?.EntryId); return Done(body.Id); });

        [Authorize(Roles = "Admin,User,Pass")]
        [HttpPost("move")]
        public IActionResult Move([FromBody] PartyEntryRequest body) => Run(() => { PartyManager.Move(body?.Id, UserId, body?.EntryId, body?.To ?? 0); return Done(body.Id); });

        /// <summary>Shuffles the songs after the one playing (reorder permission).</summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpPost("shuffle")]
        public IActionResult Shuffle([FromBody] PartyIdRequest body) => Run(() => { PartyManager.Shuffle(body?.Id, UserId); return Done(body.Id); });

        /// <summary>Repeat off / all / one (reorder permission).</summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpPost("repeat")]
        public IActionResult Repeat([FromBody] PartyRepeatRequest body) => Run(() => { PartyManager.SetRepeat(body?.Id, UserId, body?.Mode); return Done(body.Id); });

        /// <summary>
        /// Parties on the caller's network (by the address devices reach this server from) that they could ask to join:
        /// clients show these as "playing nearby". Join one with join and partyId instead of a code.
        /// </summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("nearby")]
        public IActionResult Nearby() => Ok(PartyManager.Nearby(UserId, Address, SessionId));

        /// <summary>action: play, pause, seek (positionMs), next, previous, jump (entryId), ended (entryId).</summary>
        [Authorize(Roles = "Admin,User,Pass")]
        [HttpPost("control")]
        public IActionResult Control([FromBody] PartyControlRequest body) => Run(() =>
        {
            PartyManager.Control(body?.Id, UserId, body?.Action, body?.PositionMs, body?.EntryId);
            return Done(body.Id);
        });

        /// <summary>From an invite code: the party's name, host and size, for the join screen. No sign-in needed.</summary>
        [AllowAnonymous]
        [EnableRateLimiting(Program.AuthRateLimit)]
        [HttpGet("peek")]
        public IActionResult Peek(string code)
        {
            var p = PartyManager.Peek(code);
            return p == null ? NotFound("That invite is wrong or expired.") : Ok(new { name = p.Value.Name, hostName = p.Value.Host, members = p.Value.Members });
        }

        /// <summary>
        /// Asks to join. Signed in on this server: you ask as yourself. Not signed in: give a name and you become a guest.
        /// Returns <c>{requestId, secret, partyId, joined}</c>; poll <c>join/poll</c> until the host decides.
        /// </summary>
        [AllowAnonymous]
        [EnableRateLimiting(Program.AuthRateLimit)]
        [HttpPost("join")]
        public IActionResult Join([FromBody] PartyJoinRequest body) => Run(() =>
        {
            var signedIn = User.Identity?.IsAuthenticated == true ? UserId : null;
            var r = PartyManager.Join(body?.Code, body?.Name, signedIn, signedIn != null ? Username : null, Address, signedIn != null ? SessionId : null, body?.PartyId);
            return Ok(new { requestId = r.RequestId, secret = r.Secret, partyId = r.PartyId, joined = r.Joined });
        });

        /// <summary>202 while waiting; 200 <c>{partyId, tokens}</c> once let in (tokens only for a guest, handed out once); 410 if turned away or expired.</summary>
        [AllowAnonymous]
        [HttpPost("join/poll")]
        public IActionResult JoinPoll([FromBody] PartyPollRequest body)
        {
            var (state, partyId, t) = PartyManager.Poll(body?.RequestId, body?.Secret);
            if (state == PartyManager.PollState.Pending) return StatusCode(202, new { status = "pending" });
            if (state == PartyManager.PollState.Gone) return StatusCode(410, "The host didn't let you in, or the request expired.");
            object tokens = t == null ? null : new TokenResponse(t.AccessToken, t.RefreshToken, t.ExpiresIn, t.Session._id, new TokenUser(t.User._id, t.User.Username, t.User.Type));
            return Ok(new { partyId, tokens });
        }

        /// <summary>Who is waiting to join (host only).</summary>
        [Authorize(Roles = "Admin,User")]
        [HttpGet("requests")]
        public IActionResult Requests(string id) => Run(() => Ok(PartyManager.Pending(id, UserId)));

        [Authorize(Roles = "Admin,User")]
        [HttpPost("requests/decide")]
        public IActionResult Decide([FromBody] PartyDecideRequest body) => Run(() =>
        {
            PartyManager.Decide(body?.Id, UserId, body?.RequestId, body?.Approve ?? true, Address);
            return Done(body.Id);
        });

        /// <summary>A browser that opens an invite QR instead of the app.</summary>
        [AllowAnonymous]
        [HttpGet("/auth/party")]
        public ContentResult InvitePage()
        {
            Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'";
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Content("<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>Melon</title>" +
                "<style>body{font-family:system-ui,sans-serif;max-width:32rem;margin:15vh auto;padding:0 1rem;line-height:1.5;color:#222}h1{font-size:1.5rem}</style></head>" +
                "<body><h1>You're invited to a Listening Party</h1><p>Open Watermelon or Galia, choose <b>Join a party</b>, and scan this QR code again.</p></body></html>", "text/html; charset=utf-8");
        }
    }
}
