using Melon.Models;
using MongoDB.Bson;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Melon.LocalClasses
{
    /// <summary>
    /// Filters that need another lookup before they can run: when something was last played, and whether a playlist
    /// or collection holds it.
    ///
    /// Track, album and artist searches (and collections, which are track searches) take:
    /// - "LastPlayed;Lt|Gt;when": your own last play of the song, album or artist. "Gt" is played after <c>when</c>;
    ///   "Lt" is not played since <c>when</c>, which includes never played.
    /// - Songs only: "Album.LastPlayed" and "TrackArtists.LastPlayed", the same test on the song's album or artists
    ///   (any of its artists for "Gt", none of them for "Lt").
    /// - "Playlist;Contains|NotContains;id" and "Collection;Contains|NotContains;id": the playlist or collection holds
    ///   (or doesn't hold) the song, a song from the album, or a song by the artist.
    ///
    /// <c>when</c> is a date ("2026-11-01") or a time ago: "30d", "2w", "6m", "1y" or "12h". A time ago moves with the
    /// clock, so collections using it are refreshed in the background (<see cref="CollectionUpdater"/>).
    ///
    /// Playlist and collection searches take <see cref="MixSearch{T}"/>'s filters.
    /// </summary>
    public static class ListFilters
    {
        public enum Subject { Track, Album, Artist }

        private static IMongoDatabase Db => StateManager.DbClient.GetDatabase("Melon");

        /// <summary>Whether this filter is one of these (the caller hands it to <see cref="Build{T}"/>).</summary>
        public static bool Handles(string property) =>
            property is "LastPlayed" or "Album.LastPlayed" or "TrackArtists.LastPlayed" or "Playlist" or "Collection";

        /// <summary>True when the filter's result changes as you listen, not just when the library changes.</summary>
        public static bool ChangesWithPlays(string property) =>
            property.EndsWith("LastPlayed", StringComparison.Ordinal) ||
            property.Contains("PlayCounts") || property.Contains("SkipCounts") || property.Contains("Ratings");

        /// <summary>
        /// A date, or a time ago ("30d", "2w", "6m", "1y", "12h"; a leading '-' is ignored), as UTC.
        /// </summary>
        public static bool TryParseWhen(string raw, out DateTime utc)
        {
            utc = default;
            raw = raw?.Trim() ?? "";
            if (raw.Length == 0) return false;
            var rel = raw.TrimStart('-');
            if (rel.Length >= 2 && char.IsLetter(rel[^1]) &&
                int.TryParse(rel[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= 100000)
            {
                var now = DateTime.UtcNow;
                try
                {
                    switch (char.ToLowerInvariant(rel[^1]))
                    {
                        case 'h': utc = now.AddHours(-n); return true;
                        case 'd': utc = now.AddDays(-n); return true;
                        case 'w': utc = now.AddDays(-7.0 * n); return true;
                        case 'm': utc = now.AddMonths(-n); return true;
                        case 'y': utc = now.AddYears(-n); return true;
                    }
                }
                catch (ArgumentOutOfRangeException) { return false; }
                return false;
            }
            if (!DateTime.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var d) &&
                !DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out d))
                return false;
            utc = d.Kind == DateTimeKind.Utc ? d : d.ToUniversalTime();
            return true;
        }

        /// <summary>
        /// The filter for a property <see cref="Handles"/> accepts, or null when it can't run (unknown comparison, bad
        /// date, or a property this subject doesn't have), which the searches treat as invalid filters.
        /// </summary>
        public static FilterDefinition<T> Build<T>(Subject subject, string property, string type, string value, string userId)
        {
            var f = Builders<T>.Filter;
            switch (property)
            {
                case "LastPlayed":
                    return LastPlayed<T>(subject switch { Subject.Album => "AlbumId", Subject.Artist => "ArtistIds", _ => "TrackId" }, "_id", type, value, userId);
                case "Album.LastPlayed" when subject == Subject.Track:
                    return LastPlayed<T>("AlbumId", "Album._id", type, value, userId);
                case "TrackArtists.LastPlayed" when subject == Subject.Track:
                    return LastPlayed<T>("ArtistIds", "TrackArtists._id", type, value, userId);
                case "Playlist":
                case "Collection":
                    if (type is not ("Contains" or "NotContains")) return null;
                    var tracks = MixTrackIds(property, value, userId);
                    // A playlist that's gone (or that you can't see) holds nothing.
                    if (tracks == null) return type == "Contains" ? f.In("_id", Array.Empty<string>()) : f.Empty;
                    IEnumerable<string> ids = subject switch
                    {
                        Subject.Album => Db.GetCollection<BsonDocument>("Tracks").Distinct<string>("Album._id", Builders<BsonDocument>.Filter.In("_id", tracks)).ToList(),
                        Subject.Artist => Db.GetCollection<BsonDocument>("Tracks").Distinct<string>("TrackArtists._id", Builders<BsonDocument>.Filter.In("_id", tracks)).ToList(),
                        _ => tracks
                    };
                    return type == "Contains" ? f.In("_id", ids) : f.Nin("_id", ids);
                default:
                    return null;
            }
        }

        /// <summary>
        /// "Gt": played after <c>when</c>. "Lt": no play at or after <c>when</c> (so never played counts). Reads the play
        /// log (Stats), which has an index on user + date.
        /// </summary>
        private static FilterDefinition<T> LastPlayed<T>(string statField, string field, string type, string value, string userId)
        {
            if (type is not ("Lt" or "Gt") || !TryParseWhen(value, out var when)) return null;
            var ids = PlayedSince(statField, userId, when, type == "Gt");
            return type == "Gt" ? Builders<T>.Filter.In(field, ids) : Builders<T>.Filter.Nin(field, ids);
        }

        private static List<string> PlayedSince(string statField, string userId, DateTime when, bool strictlyAfter)
        {
            if (string.IsNullOrEmpty(userId)) return new List<string>();
            var s = Builders<BsonDocument>.Filter;
            var match = s.Eq("UserId", userId) & (strictlyAfter ? s.Gt("LogDate", when) : s.Gte("LogDate", when)) & s.Ne("Type", "Skip");
            return Db.GetCollection<BsonDocument>("Stats").Distinct<string>(statField, match).ToList().Where(x => x != null).ToList();
        }

        /// <summary>Who can see a playlist or collection: its owner, viewers and editors, or anyone when it's public.</summary>
        public static FilterDefinition<BsonDocument> Visible(string id, string userId)
        {
            var f = Builders<BsonDocument>.Filter;
            var who = f.Eq("PublicViewing", true) | f.Eq("PublicEditing", true);
            if (!string.IsNullOrEmpty(userId)) who |= f.Eq("Owner", userId) | f.AnyEq("Viewers", userId) | f.AnyEq("Editors", userId);
            return f.Eq("_id", id) & who;
        }

        /// <summary>The song ids a playlist or collection holds, or null when it doesn't exist or this user can't see it.</summary>
        public static List<string> MixTrackIds(string kind, string id, string userId)
        {
            if (string.IsNullOrEmpty(id)) return null;
            var doc = Db.GetCollection<BsonDocument>(kind == "Playlist" ? "Playlists" : "Collections")
                        .Find(Visible(id, userId)).Project(Builders<BsonDocument>.Projection.Include("Tracks")).FirstOrDefault();
            if (doc == null) return null;
            var tracks = doc.GetValue("Tracks", BsonNull.Value);
            if (!tracks.IsBsonArray) return new List<string>();
            return tracks.AsBsonArray.OfType<BsonDocument>().Select(x => x.GetValue("_id", BsonNull.Value))
                         .Where(x => x.IsString).Select(x => x.AsString).Distinct().ToList();
        }

        /// <summary>
        /// Filters for playlist and collection searches (<paramref name="kind"/> is "playlist" or "collection"):
        /// - "LastPlayed;Lt|Gt;when": when you last played the playlist or collection (from api/stats/mix-play).
        /// - "Track;Contains|NotContains;id", "Album;Contains|NotContains;id", "Artist;Contains|NotContains;id": it holds
        ///   (or doesn't hold) the song, a song from the album, or a song by the artist.
        /// - "Name;Contains|Matches|Eq|NotEq;text" and "Tags;Contains|Matches|Eq|NotEq;text" (Matches: see FuzzyText).
        /// Combined like song searches: all the AND filters, or any OR filter. Returns null for an invalid filter, and an
        /// empty filter when none are given.
        /// </summary>
        public static FilterDefinition<T> MixSearch<T>(string kind, List<string> andFilters, List<string> orFilters, string userId)
        {
            var f = Builders<T>.Filter;
            FilterDefinition<T> combined = null;
            foreach (var (filters, isAnd) in new[] { (andFilters, true), (orFilters, false) })
            {
                foreach (var raw in filters ?? new List<string>())
                {
                    if (!MelonAPI.TryParseFilter(raw, out var property, out var type, out var value)) return null;
                    var one = MixFilter<T>(kind, property, type, value, userId);
                    if (one == null) return null;
                    combined = combined == null ? one : isAnd ? f.And(combined, one) : f.Or(combined, one);
                }
            }
            return combined ?? f.Empty;
        }

        private static FilterDefinition<T> MixFilter<T>(string kind, string property, string type, string value, string userId)
        {
            var f = Builders<T>.Filter;
            switch (property)
            {
                case "LastPlayed":
                {
                    if (type is not ("Lt" or "Gt") || !TryParseWhen(value, out var when)) return null;
                    var ids = new List<string>();
                    if (!string.IsNullOrEmpty(userId))
                    {
                        var m = Builders<BsonDocument>.Filter;
                        var match = m.Eq("UserId", userId) & m.Eq("Kind", kind) & (type == "Gt" ? m.Gt("LastListen", when) : m.Gte("LastListen", when));
                        ids = Db.GetCollection<BsonDocument>("MixLibrary").Distinct<string>("MixId", match).ToList();
                    }
                    return type == "Gt" ? f.In("_id", ids) : f.Nin("_id", ids);
                }
                case "Track":
                case "Album":
                case "Artist":
                {
                    if (type is not ("Contains" or "NotContains")) return null;
                    IEnumerable<string> trackIds;
                    if (property == "Track") trackIds = new[] { value };
                    else
                    {
                        var t = Builders<BsonDocument>.Filter;
                        var match = property == "Album" ? t.Eq("Album._id", value) : t.Eq("TrackArtists._id", value);
                        trackIds = Db.GetCollection<BsonDocument>("Tracks").Distinct<string>("_id", match).ToList();
                    }
                    return type == "Contains" ? f.In("Tracks._id", trackIds) : f.Nin("Tracks._id", trackIds);
                }
                case "Name":
                case "Tags":
                    return type switch
                    {
                        "Matches" => FuzzyText.Filter<T>(kind == "playlist" ? "Playlists" : "Collections", property, value),
                        "Contains" => f.Regex(property, new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(value), "i")),
                        "Eq" => f.Regex(property, new BsonRegularExpression("^" + System.Text.RegularExpressions.Regex.Escape(value) + "$", "i")),
                        "NotEq" => f.Not(f.Regex(property, new BsonRegularExpression("^" + System.Text.RegularExpressions.Regex.Escape(value) + "$", "i"))),
                        _ => null
                    };
                default:
                    return null;
            }
        }
    }
}
