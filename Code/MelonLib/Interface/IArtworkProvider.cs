using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Melon.Interface
{
    /// <summary>The kinds of artwork Melon can fill in from an online provider.</summary>
    public enum ArtworkKind
    {
        /// <summary>A square artist profile picture.</summary>
        ArtistPicture,
        /// <summary>A thin, wide artist strip, about 1000×185.</summary>
        ArtistBanner,
        /// <summary>A 16:9 artist background, for TVs and wide screens.</summary>
        ArtistLandscape,
        /// <summary>The artist's logo on a transparent background.</summary>
        ArtistLogo,
        /// <summary>A square album cover. Melon only uses one when the album has no cover of its own.</summary>
        AlbumCover
    }

    /// <summary>What Melon knows about the artist it is looking up.</summary>
    /// <param name="ArtistName">The artist name as it appears in the library.</param>
    /// <param name="MusicBrainzArtistId">The MusicBrainz artist ID, from the files' tags or looked up by name.
    /// Melon only looks it up when an enabled provider sets <see cref="IArtworkProvider.RequiresMusicBrainzId"/>.</param>
    /// <param name="AlbumNames">Album names in the library for this artist, to tell apart artists that share a name.</param>
    public sealed record ArtworkQuery(string ArtistName, string? MusicBrainzArtistId, IReadOnlyList<string> AlbumNames);

    /// <summary>What Melon knows about the album it is looking up.</summary>
    /// <param name="AlbumName">The album name as it appears in the library.</param>
    /// <param name="ArtistNames">The album artists, first one first.</param>
    /// <param name="MusicBrainzReleaseGroupId">From the files' tags, or looked up by name when a provider needs it.</param>
    /// <param name="MusicBrainzReleaseId">From the files' tags only.</param>
    /// <param name="MusicBrainzArtistId">The first album artist's MusicBrainz ID, when known.</param>
    /// <param name="Year">The release year, when the files have one.</param>
    public sealed record AlbumArtworkQuery(string AlbumName, IReadOnlyList<string> ArtistNames, string? MusicBrainzReleaseGroupId,
        string? MusicBrainzReleaseId, string? MusicBrainzArtistId, int? Year);

    /// <summary>One image a provider offers. Melon downloads, validates and stores it.</summary>
    public sealed record ArtworkCandidate(Uri Url, ArtworkKind Kind, int? Width = null, int? Height = null);

    /// <summary>Per-call services and settings Melon passes to a provider.</summary>
    public sealed class ArtworkProviderContext
    {
        /// <summary>The API key the admin entered for this provider, or null.</summary>
        public string? ApiKey { get; init; }

        /// <summary>A shared client that already sends Melon's User-Agent. Do not dispose it.</summary>
        public required HttpClient Http { get; init; }
    }

    /// <summary>
    /// A source of artist and album artwork. Register it with <see cref="IHost.Artwork"/> in your plugin's
    /// <c>Execute()</c> and unregister it in <c>Destroy()</c>. Admins enable, order and configure providers
    /// from the controllers; Melon asks enabled providers in priority order and keeps the first image found
    /// for each <see cref="ArtworkKind"/>.
    /// </summary>
    /// <example>
    /// <code>
    /// public int Execute() { Host.Artwork.Register(new MyProvider()); return 0; }
    /// public int Destroy() { Host.Artwork.Unregister("my-provider"); return 0; }
    /// </code>
    /// </example>
    public interface IArtworkProvider
    {
        /// <summary>A stable, lowercase key such as "deezer". Settings are saved under this key.</summary>
        string Id { get; }

        /// <summary>The name shown to admins.</summary>
        string Name { get; }

        /// <summary>A one-line description shown to admins.</summary>
        string Description { get; }

        /// <summary>The kinds of artwork this provider can return.</summary>
        IReadOnlyCollection<ArtworkKind> Kinds { get; }

        /// <summary>True when the provider cannot work until an admin enters an API key.</summary>
        bool RequiresApiKey => false;

        /// <summary>True when admins can enter an API key. A provider that works without one but does more with
        /// one (a shared free key with lower limits, say) sets this and leaves <see cref="RequiresApiKey"/> false;
        /// <see cref="ArtworkProviderContext.ApiKey"/> is then null until an admin enters a key.</summary>
        bool AcceptsApiKey => RequiresApiKey;

        /// <summary>Where admins can get an API key.</summary>
        string? ApiKeyUrl => null;

        /// <summary>True when the provider needs <see cref="ArtworkQuery.MusicBrainzArtistId"/> (and, for albums,
        /// <see cref="AlbumArtworkQuery.MusicBrainzReleaseGroupId"/>). Melon takes it from the files' tags or looks it
        /// up on MusicBrainz, and skips the provider for artists and albums it cannot match.</summary>
        bool RequiresMusicBrainzId => false;

        /// <summary>Whether the provider starts enabled the first time Melon sees it.</summary>
        bool EnabledByDefault => false;

        /// <summary>
        /// Finds artwork for one artist. Return an empty list when nothing matches confidently; a wrong
        /// image is worse than none. Throw <see cref="UnauthorizedAccessException"/> when the API key is rejected.
        /// Providers own their rate limiting.
        /// </summary>
        Task<IReadOnlyList<ArtworkCandidate>> FindArtistArtworkAsync(ArtworkQuery query, ArtworkProviderContext context,
            CancellationToken cancellation);

        /// <summary>
        /// Finds a cover for one album that has none of its own. Only called when <see cref="Kinds"/> includes
        /// <see cref="ArtworkKind.AlbumCover"/>. Same rules as <see cref="FindArtistArtworkAsync"/>: match the album
        /// and its artist, or return nothing.
        /// </summary>
        Task<IReadOnlyList<ArtworkCandidate>> FindAlbumArtworkAsync(AlbumArtworkQuery query, ArtworkProviderContext context,
            CancellationToken cancellation) => Task.FromResult<IReadOnlyList<ArtworkCandidate>>(Array.Empty<ArtworkCandidate>());
    }

    /// <summary>The set of artwork providers Melon can use.</summary>
    public interface IArtworkProviderRegistry
    {
        /// <summary>Adds a provider. Throws if another provider already uses its <see cref="IArtworkProvider.Id"/>.</summary>
        void Register(IArtworkProvider provider);

        /// <summary>Removes a provider. Its saved settings are kept for when it comes back.</summary>
        bool Unregister(string id);

        /// <summary>All registered providers in priority order, including disabled ones.</summary>
        IReadOnlyList<IArtworkProvider> Providers { get; }
    }
}
