using MongoDB.Bson;
using MongoDB.Driver;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Melon.LocalClasses
{
    /// <summary>
    /// The "Matches" comparison: a typo-tolerant "contains" for text fields ("tge" finds "The", "madone" finds "Madeon").
    ///
    /// How it works:
    /// 1. Every distinct value of the field (all song names, all artist names...) is read once and split into words,
    ///    lower-cased with accents and punctuation removed ("Beyoncé" -> "beyonce"). That list is cached for two minutes.
    /// 2. Each word you typed is compared with every word in that list and given a distance: 0 when a word starts with
    ///    it, otherwise the number of single-letter edits (change, add, remove, or swap two neighbours) to turn one into
    ///    the other. Changing a letter into the key next to it on a QWERTY keyboard costs only half ("tge" -> "the" is 0.5),
    ///    because that's the most common typo.
    /// 3. Only the closest words count: if anything starts with what you typed, only those; otherwise the words at the
    ///    smallest distance found (plus near ties when even the best needs a whole edit). Short words get less slack (up to 2 letters: none, 3-5 letters: 1 edit, 6+: 2 edits).
    /// 4. A value matches when every word you typed matched one of its words. The search then becomes an ordinary
    ///    "field is one of these values" database query, so it combines with every other filter and sort.
    /// </summary>
    public static class FuzzyText
    {
        private sealed class Index
        {
            public DateTime Built;
            /// <summary>Each distinct value with its normalized words.</summary>
            public List<(string Value, string[] Words)> Values = new();
            /// <summary>Every distinct word, for scoring each typed word once.</summary>
            public string[] Vocabulary = Array.Empty<string>();
        }

        private static readonly ConcurrentDictionary<string, Index> cache = new();
        private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2);

        /// <summary>
        /// The filter for "<paramref name="field"/> Matches <paramref name="query"/>" on documents in
        /// <paramref name="collection"/> (works for text and for lists of text, like genres).
        /// </summary>
        public static FilterDefinition<T> Filter<T>(string collection, string field, string query)
        {
            var values = MatchingValues(collection, field, query);
            return Builders<T>.Filter.In(field, values);
        }

        public static List<string> MatchingValues(string collection, string field, string query)
        {
            var typed = Words(query);
            if (typed.Length == 0) return new List<string>();
            var index = GetIndex(collection, field);
            var allowed = typed.Select(t => Closest(t, index.Vocabulary)).ToArray();
            return index.Values.Where(v => allowed.All(set => v.Words.Any(set.Contains))).Select(v => v.Value).ToList();
        }

        private static Index GetIndex(string collection, string field)
        {
            var key = collection + "|" + field;
            if (cache.TryGetValue(key, out var idx) && DateTime.UtcNow - idx.Built < Fresh) return idx;
            // Distinct values, streamed (a "distinct" command caps its answer at 16 MB). Unwind flattens lists of names.
            var pipeline = new[]
            {
                new BsonDocument("$project", new BsonDocument("v", "$" + field)),
                new BsonDocument("$unwind", "$v"),
                new BsonDocument("$match", new BsonDocument("v", new BsonDocument("$type", "string"))),
                new BsonDocument("$group", new BsonDocument("_id", "$v")),
            };
            var db = StateManager.DbClient.GetDatabase("Melon");
            var built = new Index { Built = DateTime.UtcNow };
            var vocab = new HashSet<string>();
            using (var cursor = db.GetCollection<BsonDocument>(collection).Aggregate<BsonDocument>(pipeline, new AggregateOptions { AllowDiskUse = true }))
            {
                while (cursor.MoveNext())
                {
                    foreach (var doc in cursor.Current)
                    {
                        var value = doc["_id"].AsString;
                        var words = Words(value);
                        if (words.Length == 0) continue;
                        built.Values.Add((value, words));
                        vocab.UnionWith(words);
                    }
                }
            }
            built.Vocabulary = vocab.ToArray();
            cache[key] = built;
            return built;
        }

        /// <summary>The words that count as a match for one typed word (see the class summary, steps 2 and 3).</summary>
        private static HashSet<string> Closest(string typed, string[] vocabulary)
        {
            double slack = typed.Length <= 2 ? 0 : typed.Length <= 5 ? 1 : 2;
            var scored = new List<(string Word, double Score)>();
            double best = double.MaxValue;
            foreach (var w in vocabulary)
            {
                double s;
                if (w.StartsWith(typed, StringComparison.Ordinal)) s = 0;
                else if (slack == 0) continue;
                else
                {
                    // The whole word, or its start when it's longer (so a half-typed word with a typo still finds it).
                    // Matching only the start is weaker evidence, so it costs half an edit more.
                    s = Distance(typed, w, slack);
                    if (w.Length > typed.Length) s = Math.Min(s, Distance(typed, w[..typed.Length], slack) + 0.5);
                }
                if (s > slack) continue;
                scored.Add((w, s));
                if (s < best) best = s;
            }
            // A near-perfect best ("tge" -> "the", 0.5) stands alone; when even the best is a stretch, near ties count
            // too ("madone" is 1.5 from "madonna" and 2 from "madeon", so both).
            double cut = best >= 1 ? best + 0.5 : best;
            return scored.Where(x => x.Score <= cut).Select(x => x.Word).ToHashSet();
        }

        /// <summary>
        /// Edit distance with neighbour swaps (optimal string alignment), where changing a letter into an adjacent key
        /// costs 0.5. Gives up early (returns more than <paramref name="limit"/>) once it can't come in under it.
        /// </summary>
        public static double Distance(string a, string b, double limit)
        {
            if (Math.Abs(a.Length - b.Length) > limit) return limit + 1;
            var d = new double[a.Length + 1, b.Length + 1];
            for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= b.Length; j++) d[0, j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                double rowBest = double.MaxValue;
                for (int j = 1; j <= b.Length; j++)
                {
                    double sub = a[i - 1] == b[j - 1] ? 0 : Near(a[i - 1], b[j - 1]) ? 0.5 : 1;
                    double v = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + sub);
                    if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) v = Math.Min(v, d[i - 2, j - 2] + 1);
                    d[i, j] = v;
                    if (v < rowBest) rowBest = v;
                }
                if (rowBest > limit) return limit + 1;
            }
            return d[a.Length, b.Length];
        }

        private static readonly string[] Rows = { "1234567890", "qwertyuiop", "asdfghjkl", "zxcvbnm" };
        private static readonly Dictionary<char, (int Row, int Col)> Keys = Rows
            .SelectMany((row, r) => row.Select((c, col) => (c, r, col))).ToDictionary(x => x.c, x => (x.r, x.col));

        /// <summary>Next to each other on a QWERTY keyboard (same row, or the row above/below within one key).</summary>
        private static bool Near(char x, char y)
        {
            if (!Keys.TryGetValue(x, out var a) || !Keys.TryGetValue(y, out var b)) return false;
            return Math.Abs(a.Row - b.Row) <= 1 && Math.Abs(a.Col - b.Col) <= 1;
        }

        /// <summary>Lower-case words with accents and punctuation removed: "Beyoncé - Halo (Live)" -> beyonce, halo, live.</summary>
        public static string[] Words(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
            var sb = new StringBuilder(text.Length);
            foreach (var ch in text.Normalize(NormalizationForm.FormD))
            {
                var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
                if (cat == UnicodeCategory.NonSpacingMark) continue;
                sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ');
            }
            return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
        }
    }
}
