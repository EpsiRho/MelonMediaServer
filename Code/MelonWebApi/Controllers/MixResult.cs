using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace MelonWebApi.Controllers;

internal static class MixResult
{
    public static T Read<T>(BsonDocument row)
    {
        var art = row.GetValue("ArtworkPath", BsonNull.Value);
        row.Remove("ArtworkPath");
        row["HasArtwork"] = art.IsString && !string.IsNullOrWhiteSpace(art.AsString);
        return BsonSerializer.Deserialize<T>(row);
    }
}
