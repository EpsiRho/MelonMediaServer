using Melon.Models;
using MongoDB.Driver;
using Serilog;

namespace Melon.LocalClasses;

/// <summary>Indexes on the Stats collection (play log).</summary>
public static class StatsIndexes
{
    /// <summary>Stats lookups for one user over a date range (discover/time, on-this-day, deep-cuts).</summary>
    public static void EnsureIndexes(IMongoDatabase db)
    {
        try
        {
            var keys = Builders<PlayStat>.IndexKeys;
            db.GetCollection<PlayStat>("Stats").Indexes.CreateOne(
                new CreateIndexModel<PlayStat>(keys.Ascending(x => x.UserId).Ascending(x => x.LogDate), new CreateIndexOptions { Name = "user_logdate" }));
            // Plays by type and time: lets the play-days grouping (streaks, active days) read only the index.
            db.GetCollection<PlayStat>("Stats").Indexes.CreateOne(
                new CreateIndexModel<PlayStat>(keys.Ascending(x => x.UserId).Ascending(x => x.Type).Ascending(x => x.LogDate), new CreateIndexOptions { Name = "user_type_logdate" }));
        }
        catch (Exception ex) { Log.Warning("Stats indexes couldn't be created: {Message}", ex.Message); }
    }
}
