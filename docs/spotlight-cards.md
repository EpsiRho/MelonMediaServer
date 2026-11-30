# Spotlight cards

Spotlight in Watermelon is a set of full-screen cards. Each card is a grid of up to 48 songs, albums or artists, and the whole card can be played or shuffled. This page lists the server endpoints the cards use. All of them need the `Admin` or `User` role and work on the signed-in user's own plays.

Most return a list of `DbLink` (`{ _id, Name }`). `count` defaults to 50. Where there's a `page`, it skips `page * count` items of that call's order; since the order is random each call, paging is only useful for "load a bit more" in one go, not for stable pages.

## Chrono Mix: `GET api/discover/time`

Unchanged params: `time`, `span` (days, default 5), `count` (default 100), `enableTrackLinks`, `includeArtists`, `includeGenres`, `includeRecent`.

Picks tracks you tend to play around this time of day. It looks at your plays in the last `span` days within 30 minutes either side of `time`, then mixes those tracks with other tracks by the same artists (and their connected artists) and the same genres. Tracks you actually played come up a bit more often. With `enableTrackLinks`, a track's linked next track is moved right after it if both made the list.

The client shows it as a song grid.

### What changed

It used to be very slow. Now:

- The Stats query filters by the current user and date in Mongo (it used to read everyone's plays). There's a new index on Stats `(UserId, LogDate)`, made on startup.
- Artist and genre tracks come from one `$in` query each, returning only ids. It used to run one query per artist and load full tracks.
- Ids are shuffled first and only the final `count` tracks are loaded (id, name, nextTrack).
- Track linking runs over that final list with a lookup table, not O(n²) over the whole library.

## Era: `GET api/discover/era`

Params: `from`, `to` (dates, e.g. `1990-01-01`), optional `genres` and `artists` (repeat the param for more than one; artists are ids), `count`, `page`.

Random tracks whose release date falls in the range. Tracks you've played or rated get a small push toward the front. Different order every call.

The client shows a song grid titled with the era (e.g. "The 90s").

## Fresh: `GET api/discover/unheard`

Params: `kind` = `track`, `album` or `artist` (default `track`), `count`, `page`.

Things in your library you've never played (no play count for you, or 0). Random order, with newer additions given a slight head start.

The client shows a grid of whichever kind it asked for.

## On This Day: `GET api/discover/on-this-day`

Params: `count` (applies to each list), optional `date` (defaults to today in the server's timezone, so the card changes at the owner's midnight). Plays are matched by their date in the server's timezone; album release dates are matched as stored.

Returns an object, not a list:

```json
{ "played": [DbLink], "anniversaries": [DbLink] }
```

- `played`: tracks you played on this month and day in earlier years, most played first.
- `anniversaries`: albums released on this month and day in an earlier year, random order. Albums with no release date are skipped.

The client shows the played tracks as the grid, and can use the anniversaries for a second row or a "Released on this day" card. If both are empty, the card is hidden.

## Deep Cuts: `GET api/discover/deep-cuts`

Params: `count`, `page`, `maxPlays` (default 1).

Your top 25 albums and top 15 artists by plays, then their tracks you've played `maxPlays` times or fewer. Never-played tracks come slightly ahead.

The client shows a song grid.

## Streaks

No endpoint. The client works these out from `api/stats/recent-tracks` (songs played on each of the last 2+ days).
