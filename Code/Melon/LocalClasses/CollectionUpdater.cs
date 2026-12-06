using Melon.Models;
using MongoDB.Bson;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Melon.LocalClasses
{
    /// <summary>
    /// Refreshes collections' song lists, in dependency order: a collection that filters on another collection
    /// ("Collection;Contains;id") is refreshed after that collection, so it sees its new songs. Loops (A filters on B,
    /// B filters on A) are refused when filters are added; any already saved are refreshed once, in id order, after
    /// the rest.
    /// </summary>
    public static class CollectionUpdater
    {
        private static readonly object gate = new();
        private static IMongoCollection<Collection> Collections => StateManager.DbClient.GetDatabase("Melon").GetCollection<Collection>("Collections");

        private static IEnumerable<(string Property, string Type, string Value)> Filters(IEnumerable<string> andFilters, IEnumerable<string> orFilters) =>
            (andFilters ?? Enumerable.Empty<string>()).Concat(orFilters ?? Enumerable.Empty<string>())
                .Select(x => MelonAPI.TryParseFilter(x, out var p, out var t, out var v) ? (p, t, v) : (null, null, null))
                .Where(x => x.Item1 != null);

        /// <summary>The collections this collection's filters read.</summary>
        public static HashSet<string> CollectionsUsed(IEnumerable<string> andFilters, IEnumerable<string> orFilters) =>
            Filters(andFilters, orFilters).Where(x => x.Property == "Collection").Select(x => x.Value).ToHashSet();

        private static bool UsesPlaylist(Collection c, string playlistId) =>
            Filters(c.AndFilters, c.OrFilters).Any(x => x.Property == "Playlist" && x.Value == playlistId);

        private static bool ChangesWithPlays(Collection c) =>
            Filters(c.AndFilters, c.OrFilters).Any(x => ListFilters.ChangesWithPlays(x.Property));

        /// <summary>Every collection's filters, without the song lists.</summary>
        private static List<Collection> LoadAll() =>
            Collections.Find(Builders<Collection>.Filter.Empty)
                       .Project<Collection>(Builders<Collection>.Projection.Exclude(x => x.Tracks)).ToList();

        /// <summary>
        /// Orders collections so each comes after the collections it filters on (Kahn's algorithm: repeatedly take the
        /// collections whose dependencies are all done). Whatever is left over is in a loop, or depends on one.
        /// </summary>
        public static List<Collection> Order(List<Collection> all, out List<Collection> looped)
        {
            var byId = all.Where(x => x._id != null).GroupBy(x => x._id).ToDictionary(g => g.Key, g => g.First());
            var waitingOn = byId.ToDictionary(kv => kv.Key, kv => CollectionsUsed(kv.Value.AndFilters, kv.Value.OrFilters).Where(byId.ContainsKey).ToHashSet());
            var usedBy = byId.Keys.ToDictionary(k => k, _ => new List<string>());
            foreach (var (id, deps) in waitingOn) foreach (var d in deps) usedBy[d].Add(id);

            var ready = new SortedSet<string>(waitingOn.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key), StringComparer.Ordinal);
            var order = new List<Collection>();
            while (ready.Count > 0)
            {
                var id = ready.Min;
                ready.Remove(id);
                order.Add(byId[id]);
                foreach (var next in usedBy[id])
                {
                    var deps = waitingOn[next];
                    if (deps.Remove(id) && deps.Count == 0) ready.Add(next);
                }
            }
            var done = order.Select(x => x._id).ToHashSet();
            looped = byId.Values.Where(x => !done.Contains(x._id)).OrderBy(x => x._id, StringComparer.Ordinal).ToList();
            return order;
        }

        /// <summary>
        /// Whether giving collection <paramref name="id"/> these filters would make a loop: following "filters on"
        /// links from the collections they read leads back to <paramref name="id"/> (or they read it directly).
        /// </summary>
        public static bool WouldLoop(string id, IEnumerable<string> andFilters, IEnumerable<string> orFilters)
        {
            var start = CollectionsUsed(andFilters, orFilters);
            if (start.Count == 0) return false;
            var uses = LoadAll().Where(x => x._id != null).GroupBy(x => x._id)
                                .ToDictionary(g => g.Key, g => CollectionsUsed(g.First().AndFilters, g.First().OrFilters));
            var seen = new HashSet<string>();
            var stack = new Stack<string>(start);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur == id) return true;
                if (!seen.Add(cur) || !uses.TryGetValue(cur, out var next)) continue;
                foreach (var n in next) stack.Push(n);
            }
            return false;
        }

        /// <summary>Re-runs one collection's filters and saves its songs. False when its filters can't run.</summary>
        private static bool Refresh(Collection c)
        {
            if (c.StaticMembership) return true;
            var tracks = MelonAPI.FindTracks(c.AndFilters, c.OrFilters, c.Owner, -1, -1);
            if (tracks == null) return false;
            var links = tracks.Select(x => new DbLink(x)).ToList();
            // Only the song list changes, so a rename made meanwhile isn't undone.
            Collections.UpdateOne(Builders<Collection>.Filter.Eq(x => x._id, c._id),
                Builders<Collection>.Update.Set(x => x.Tracks, links).Set(x => x.TrackCount, links.Count));
            return true;
        }

        private static void RefreshInOrder(List<Collection> all, Func<Collection, bool> include, Action onEach = null)
        {
            var order = Order(all, out var looped);
            if (looped.Count > 0)
            {
                Serilog.Log.Warning("Collections that filter on each other in a loop (refreshed once, in no particular order): {Ids}",
                    string.Join(", ", looped.Select(x => x._id)));
            }
            foreach (var c in order.Concat(looped))
            {
                if (!include(c)) continue;
                try
                {
                    if (!Refresh(c)) Serilog.Log.Warning("Collection {Id} has filters that can't run; its songs were left as they were", c._id);
                }
                catch (Exception ex) when (ex is MongoException or TimeoutException)
                {
                    Serilog.Log.Warning(ex, "Couldn't refresh collection {Id}", c._id);
                }
                onEach?.Invoke();
            }
        }

        /// <summary>Refreshes every collection, in dependency order (after a scan).</summary>
        public static void UpdateAll(Action<long> found = null, Action onEach = null)
        {
            lock (gate)
            {
                var all = LoadAll();
                found?.Invoke(all.Count);
                RefreshInOrder(all, _ => true, onEach);
            }
        }

        /// <summary>
        /// The collections that need a refresh because these changed: the ones that filter on them, then the ones that
        /// filter on those, and so on. <paramref name="seed"/> picks the first ring.
        /// </summary>
        private static HashSet<string> Downstream(List<Collection> all, Func<Collection, bool> seed)
        {
            var usedBy = new Dictionary<string, List<string>>();
            foreach (var c in all.Where(x => x._id != null))
                foreach (var d in CollectionsUsed(c.AndFilters, c.OrFilters))
                    (usedBy.TryGetValue(d, out var l) ? l : usedBy[d] = new List<string>()).Add(c._id);
            var hit = all.Where(seed).Select(x => x._id).Where(x => x != null).ToHashSet();
            var stack = new Stack<string>(hit);
            while (stack.Count > 0)
                if (usedBy.TryGetValue(stack.Pop(), out var users))
                    foreach (var u in users) if (hit.Add(u)) stack.Push(u);
            return hit;
        }

        /// <summary>Refreshes the collections that filter on this collection, directly or through others.</summary>
        public static void CollectionChanged(string id) => Run(all => Downstream(all, c => CollectionsUsed(c.AndFilters, c.OrFilters).Contains(id)));

        /// <summary>Refreshes the collections that filter on this playlist, directly or through others.</summary>
        public static void PlaylistChanged(string id) => Run(all => Downstream(all, c => UsesPlaylist(c, id)));

        /// <summary>Same as the others, in the background so a request isn't held up.</summary>
        public static void InBackground(Action work) => Task.Run(() =>
        {
            try { work(); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "Background collection refresh failed"); }
        });

        private static void Run(Func<List<Collection>, HashSet<string>> pick)
        {
            lock (gate)
            {
                var all = LoadAll();
                var ids = pick(all);
                if (ids.Count == 0) return;
                RefreshInOrder(all, c => ids.Contains(c._id));
            }
        }

        /// <summary>
        /// Collections whose songs change as people listen (last played, play counts, ratings), and any that filter on
        /// them, are refreshed every 15 minutes; others change only with the library and are refreshed after scans.
        /// </summary>
        public static async Task RunAsync(CancellationToken stopping)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
            try
            {
                while (await timer.WaitForNextTickAsync(stopping))
                {
                    if (MelonScanner.Scanning || !ServerAdministration.Instance.GetStatus().DatabaseConnected) continue;
                    try
                    {
                        await Task.Run(() => Run(all => Downstream(all, c => !c.StaticMembership && ChangesWithPlays(c))), stopping);
                    }
                    catch (Exception ex) when (!stopping.IsCancellationRequested)
                    {
                        Serilog.Log.Warning(ex, "Collection refresh failed");
                    }
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        }
    }
}
