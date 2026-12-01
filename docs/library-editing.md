# Editing the library

These endpoints fix tags that came in wrong: rename things, move tracks between albums, merge duplicates, and delete. All of them need the `Admin` role.

An edit changes the database straight away, so clients see it at once. Then the server writes the change into the audio files' tags in the background, so the next scan reads the same thing back. Edits are refused with `409` while a library scan is running; try again when it's done.

## How edits stick

- Each file that needs new tags gets a job in the `TagJobs` collection. Jobs survive a restart.
- A job writes the track's current database state, so five quick edits to one track cost one file write.
- Artists are written twice: in the normal tag (`ARTIST`, `ALBUMARTIST`) and in the multi-value tag (`ARTISTS`, `ALBUMARTISTS`). The scanner reads the multi-value tag first and never splits it, so names like "Tyler, The Creator" or "Chase & Status" come back whole.
- Before a scan reads anything, it writes every pending job. A scan never reads a file that's behind.
- Names copied into other documents follow a rename: track names in playlists, collections and queues; album names on tracks and in variant links; artist names on tracks, albums and connected artists.

## Edit endpoints

Every edit returns an `EditResult`: `{ EditId, Files, Id, Message }`. `Files` is how many files will be written, and `Id` is the document the edit ended on (a merge target, or the album a track moved to). Only the fields you send change; leave the rest out.

### `PUT api/update/track?id=`

Body: `TrackEdit`. Fields: `Name`, `Position`, `Disc`, `Year`, `ReleaseDate`, `ISRC`, `MusicBrainzID`, `TrackGenres`, `Chapters`, `Album`, `TrackArtists`, `Ratings`.

- `TrackArtists` is a list of `{ _id }` or `{ Name }`. A name uses the artist with that name (ignoring case), or makes a new one.
- `Album` is `{ _id }` to move the track to that album, or `{ Name }` to move it to the album with that name and the track's album artists, made if there isn't one.
- `Ratings` only changes your own rating.
- Sending a whole track (the old way) still works.

### `PUT api/update/tracks`

Body: `{ Ids: [...], Edit: TrackEdit }`. Applies one edit to several tracks: set their artists, genres, disc or year, or move them all to an album. `Name` can't be set this way.

### `PUT api/update/album?id=`

Body: `AlbumEdit`. Fields: `Name`, `Bio`, `Publisher`, `ReleaseStatus`, `ReleaseType`, `ReleaseDate`, `AlbumArtists`, `AlbumGenres`, `Ratings`.

- `ReleaseDate` and `AlbumGenres` are set on every track of the album, since an album's date and genres come from its tracks.
- Renaming an album to the name and artists of another album puts them together, the same way the scanner would. If their disc and track numbers clash (two copies of one release), they're linked as variants instead of merged.
- Fields only the scanner sets (track counts, variants, art paths) can't be changed here.

### `PUT api/update/artist?id=`

Body: `ArtistEdit`. Fields: `Name`, `Bio`, `Genres`, `Ratings`.

Renaming an artist to a name another artist already has merges this one into it. Changing only the case ("JR JR" to "Jr Jr") is a plain rename.

### `POST api/update/artist/merge` and `POST api/update/album/merge`

Body: `{ TargetId, SourceIds: [...] }`. The sources are folded into the target and removed.

- For artists, every credit moves to the target. For albums, every track does.
- Plays and skips add up per user. The target's ratings win; a source's rating fills in for users who hadn't rated the target.
- Artwork, bios and genres carry over where the target has none.
- Play history moves to the target.

### `GET api/update/jobs?count=25`

The latest edits, newest first: `{ _id, Description, CreatedUtc, Files, Pending, Failed, Written, Failures }`. `Failures` lists the files that couldn't be written (read-only, in use, unsupported) with the error. A file is tried 3 times before it counts as failed.

### `POST api/update/jobs/retry`

Puts failed files back in the queue.

## Deleting

Deleting removes the files from disk. It doesn't happen right away: deleted tracks leave the library at once, then wait (30 minutes by default) before their files are deleted. Until then they can be recovered.

- **`POST api/track/delete?ids=`** deletes tracks.
- **`POST api/album/delete?id=`** deletes an album and all its tracks.
- **`POST api/artist/delete?id=`** deletes an artist's releases (albums they're the album artist of) and tracks only they're credited on. On anyone else's tracks they're only taken off the credits.
- **`GET api/trash`** lists the tracks waiting to be deleted, soonest first, with `SecondsLeft` and who deleted them. `PurgeError` is set if a file couldn't be deleted; it's tried again every 30 seconds.
- **`POST api/trash/recover?ids=`** puts tracks back, with their album and artists if those went too. Once the wait is over it's too late (`404`).

While a track waits, it's out of every library endpoint: its document lives in the `Trash` collection, not `Tracks`. Scans leave its file alone. An album or artist left with nothing waits the same way in `TrashDocs`.

When the wait is over, the purge:

- deletes the file, and its lyrics file if no other track uses it;
- deletes the folder if it's now empty (a folder with art or notes left in it stays);
- takes the track out of playlists, collections and queues;
- deletes an emptied album's or artist's artwork.

Play history keeps its records. `api/tracks` returns a deleted track as `{ _id, Name: "Removed song", Removed: true }`, and `api/stats/recent-tracks` marks it with `Removed: true`. That's true from the moment it's deleted, and stays after the purge.

### The wait

The wait is a server setting, `DeletionGraceMinutes`, from 0 to 43200 (30 days). Set it from the controller (CLI or GUI, on the database page, under Maintenance), or with:

- `GET api/settings/db/deletion-grace-minutes`
- `POST api/settings/db/deletion-grace-minutes?minutes=`

A database reset calls off pending deletions: no file is deleted.

## Creating

- **`POST api/artist/create?name=`** returns the id of the artist with that name, or makes one.
- **`POST api/album/create?name=`** makes an empty album. An empty album is removed by the next scan, so usually it's easier to move tracks to a new album by name with `api/update/track`.
