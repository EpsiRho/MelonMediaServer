using System.Security.Claims;
using Melon.LocalClasses;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MelonWebApi.Controllers;

// One row per listener and mix. Editing a shared playlist cannot overwrite another listener's pins or plays.
public sealed class MixLibraryEntry
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string _id { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string UserId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string MixId { get; set; } = "";
    public bool Pinned { get; set; }
    public bool Added { get; set; }
    public long Plays { get; set; }
    public DateTime? LastListen { get; set; }
}

[ApiController]
[Authorize(Roles = "Admin,User")]
[Route("api/mixes")]
public sealed class MixLibraryController : ControllerBase
{
    private string? Listener => User.FindFirstValue(ClaimTypes.UserData);
    private static IMongoDatabase Database => StateManager.DbClient.GetDatabase("Melon");
    private static IMongoCollection<MixLibraryEntry> Entries => Database.GetCollection<MixLibraryEntry>("MixLibrary");

    private static FilterDefinition<BsonDocument> Visible(string id, string user)
    {
        var f = Builders<BsonDocument>.Filter;
        return f.Eq("_id", id) & (f.Eq("Owner", user) | f.Eq("PublicViewing", true) |
            f.Eq("PublicEditing", true) | f.AnyEq("Viewers", user) | f.AnyEq("Editors", user));
    }

    private IActionResult? CheckMix(string kind, string id, out string listener)
    {
        listener = Listener ?? "";
        if (listener.Length == 0) return Forbid();
        if (kind is not ("playlist" or "collection") || string.IsNullOrWhiteSpace(id)) return BadRequest();
        var table = Database.GetCollection<BsonDocument>(kind == "playlist" ? "Playlists" : "Collections");
        return table.Find(Visible(id, listener)).Project(Builders<BsonDocument>.Projection.Include("_id")).FirstOrDefault() == null
            ? NotFound() : null;
    }

    private static void Update(string listener, string kind, string id, UpdateDefinition<MixLibraryEntry> changes)
    {
        var key = listener + ":" + kind + ":" + id;
        var edit = changes.SetOnInsert(x => x.UserId, listener).SetOnInsert(x => x.Kind, kind).SetOnInsert(x => x.MixId, id);
        Entries.UpdateOne(x => x._id == key, edit, new UpdateOptions { IsUpsert = true });
    }

    [HttpPut("preferences")]
    public IActionResult Preferences(string kind, string id, bool? pinned = null, bool? added = null)
    {
        if (CheckMix(kind, id, out var listener) is { } error) return error;
        var edits = new List<UpdateDefinition<MixLibraryEntry>>();
        if (pinned.HasValue) edits.Add(Builders<MixLibraryEntry>.Update.Set(x => x.Pinned, pinned.Value));
        if (added.HasValue) edits.Add(Builders<MixLibraryEntry>.Update.Set(x => x.Added, added.Value));
        if (edits.Count == 0) return BadRequest("Supply pinned or added.");
        Update(listener, kind, id, Builders<MixLibraryEntry>.Update.Combine(edits));
        return NoContent();
    }

    [HttpPost("~/api/stats/mix-play")]
    public IActionResult RecordPlay(string kind, string id)
    {
        if (CheckMix(kind, id, out var listener) is { } error) return error;
        Update(listener, kind, id, Builders<MixLibraryEntry>.Update.Inc(x => x.Plays, 1).Max(x => x.LastListen, DateTime.UtcNow));
        return NoContent();
    }

    [HttpGet("library")]
    public IActionResult Library(int page = 0, int count = 100) =>
        Read(page, count, "id", Listener, false);

    [HttpGet("~/api/stats/mixes")]
    public IActionResult Stats(int page = 0, int count = 100, string sort = "recent", string? userId = null) =>
        Read(page, count, sort, string.IsNullOrEmpty(userId) ? Listener : userId, true);

    private IActionResult Read(int page, int count, string sort, string? listener, bool stats)
    {
        if (string.IsNullOrEmpty(Listener)) return Forbid();
        if (listener != Listener && (!stats || !User.IsInRole("Admin"))) return Forbid();
        if (page < 0 || count is < 1 or > 500 || (long)page * count > int.MaxValue) return BadRequest();
        var f = Builders<MixLibraryEntry>.Filter;
        var query = f.Eq(x => x.UserId, listener);
        if (stats) query &= f.Gt(x => x.Plays, 0);
        var order = Builders<MixLibraryEntry>.Sort;
        var sorting = sort switch {
            "recent" => order.Descending(x => x.LastListen).Ascending(x => x._id),
            "top" => order.Descending(x => x.Plays).Ascending(x => x._id),
            _ => order.Ascending(x => x._id)
        };
        var rows = Entries.Find(query).Sort(sorting).Skip(page * count).Limit(count).ToList();
        if (stats) return Ok(rows.Select(x => new { x.Kind, x.MixId, x.Plays, x.LastListen }));
        return Ok(rows.Select(x => new { x.Kind, x.MixId, x.Pinned, x.Added, x.Plays, x.LastListen }));
    }

    [HttpGet("~/api/playlists/find")]
    public IActionResult Find(string id, string name = "", string? trackId = null, int page = 0, int count = 100, bool includeCredits = false)
    {
        if (string.IsNullOrEmpty(Listener)) return Forbid();
        if (page < 0 || count is < 1 or > 500) return BadRequest();
        var playlist = Database.GetCollection<BsonDocument>("Playlists").Find(Visible(id, Listener))
            .Project(Builders<BsonDocument>.Projection.Include("Tracks")).FirstOrDefault();
        if (playlist == null) return NotFound();
        var tracks = playlist.GetValue("Tracks", BsonNull.Value);
        if (!tracks.IsBsonArray) return Ok(Array.Empty<int>());
        HashSet<string> credits = [];
        if (includeCredits && name.Length > 0)
        {
            var ids = tracks.AsBsonArray.OfType<BsonDocument>().Select(link => link.GetValue("_id", "").AsString).Distinct();
            var f = Builders<BsonDocument>.Filter;
            var pattern = new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(name), "i");
            var match = f.In("_id", ids) & (f.Regex("Name", pattern) | f.Regex("Album.Name", pattern) | f.Regex("TrackArtists.Name", pattern));
            credits = Database.GetCollection<BsonDocument>("Tracks").Find(match)
                .Project(Builders<BsonDocument>.Projection.Include("_id")).ToList().Select(row => row["_id"].AsString).ToHashSet();
        }
        var results = tracks.AsBsonArray.Select((link, index) => (link, index)).Where(x => x.link.IsBsonDocument &&
            (trackId == null || x.link.AsBsonDocument.GetValue("_id", "").ToString() == trackId) &&
            (credits.Contains(x.link.AsBsonDocument.GetValue("_id", "").AsString) ||
            x.link.AsBsonDocument.GetValue("Name", "").ToString()!.Contains(name, StringComparison.OrdinalIgnoreCase)));
        return Ok(results.Skip((int)Math.Min(int.MaxValue, (long)page * count)).Take(count).Select(x => x.index));
    }
}
