// Copyright 2026 Entex Interactive

using System.Globalization;
using Parallel.Core.Model;

namespace Parallel.Core.Engine
{
    /// <summary>
    /// Which snapshots to keep. Each rule keeps the newest snapshot in each of the last N periods (<see cref="Unlimited"/>: every period).
    /// Rules are applied separately to each machine's snapshots. Whatever the rules say, these are always kept:
    /// restore points, and the newest snapshot of each set of backed-up folders (so a folder that was removed from the sources, or backed up
    /// on its own, never loses its last copy).
    /// </summary>
    public sealed record RetentionPolicy
    {
        public const int Unlimited = -1;

        public int Last { get; init; }
        public int Hourly { get; init; }
        public int Daily { get; init; }
        public int Weekly { get; init; }
        public int Monthly { get; init; }
        public int Yearly { get; init; }

        /// <summary>Keep every snapshot newer than this.</summary>
        public TimeSpan? Within { get; init; }

        public bool IsEmpty => Last == 0 && Hourly == 0 && Daily == 0 && Weekly == 0 && Monthly == 0 && Yearly == 0 && Within is null;

        public override string ToString()
        {
            List<string> parts = new();
            static string N(int n) => n == Unlimited ? "all" : n.ToString(CultureInfo.InvariantCulture);
            if (Within != null) parts.Add(Within.Value.TotalDays == 1 ? "everything from the last day" : $"everything from the last {Within.Value.TotalDays:N0} days");
            if (Last != 0) parts.Add($"last {N(Last)}");
            if (Hourly != 0) parts.Add($"{N(Hourly)} hourly");
            if (Daily != 0) parts.Add($"{N(Daily)} daily");
            if (Weekly != 0) parts.Add($"{N(Weekly)} weekly");
            if (Monthly != 0) parts.Add($"{N(Monthly)} monthly");
            if (Yearly != 0) parts.Add($"{N(Yearly)} yearly");
            return parts.Count == 0 ? "(none)" : string.Join(", ", parts);
        }

        /// <summary>
        /// Splits snapshots into those to keep and those to forget.
        /// </summary>
        /// <exception cref="InvalidOperationException">The policy is empty (it would forget everything).</exception>
        public (List<(string Id, Snapshot Snapshot)> Keep, List<(string Id, Snapshot Snapshot)> Forget) Apply(IEnumerable<(string Id, Snapshot Snapshot)> snapshots, DateTimeOffset? now = null)
        {
            if (IsEmpty) throw new InvalidOperationException("The retention policy is empty, which would forget every snapshot. Give at least one --keep option.");

            DateTimeOffset reference = now ?? DateTimeOffset.Now;
            List<(string, Snapshot)> keep = new();
            List<(string, Snapshot)> forget = new();

            // One group per machine: adding a folder to the sources does not start a separate history.
            IEnumerable<IGrouping<string, (string Id, Snapshot Snapshot)>> groups = snapshots.GroupBy(s => s.Snapshot.Host.ToLowerInvariant());

            foreach (IGrouping<string, (string Id, Snapshot Snapshot)> group in groups)
            {
                List<(string Id, Snapshot Snapshot)> ordered = group.OrderByDescending(s => s.Snapshot.Time).ToList();
                HashSet<string> kept = new();

                foreach ((string id, Snapshot s) in ordered) if (s.IsRestorePoint) kept.Add(id);
                HashSet<string> pathSets = new(StringComparer.Ordinal);
                foreach ((string id, Snapshot s) in ordered) if (pathSets.Add(string.Join("\n", s.Paths.OrderBy(p => p, StringComparer.Ordinal)))) kept.Add(id);

                for (int i = 0; i < ordered.Count && (Last == Unlimited || i < Last); i++) kept.Add(ordered[i].Id);
                if (Within != null) foreach ((string id, Snapshot s) in ordered) if (reference - s.Time <= Within.Value) kept.Add(id);

                KeepBuckets(ordered, Hourly, t => t.ToString("yyyy-MM-dd HH", CultureInfo.InvariantCulture), kept);
                KeepBuckets(ordered, Daily, t => t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), kept);
                KeepBuckets(ordered, Weekly, t => $"{ISOWeek.GetYear(t.DateTime)}-W{ISOWeek.GetWeekOfYear(t.DateTime)}", kept);
                KeepBuckets(ordered, Monthly, t => t.ToString("yyyy-MM", CultureInfo.InvariantCulture), kept);
                KeepBuckets(ordered, Yearly, t => t.ToString("yyyy", CultureInfo.InvariantCulture), kept);

                foreach ((string Id, Snapshot Snapshot) s in ordered) (kept.Contains(s.Id) ? keep : forget).Add(s);
            }

            return (keep, forget);
        }

        private static void KeepBuckets(List<(string Id, Snapshot Snapshot)> newestFirst, int count, Func<DateTimeOffset, string> bucket, HashSet<string> kept)
        {
            if (count == 0) return;
            HashSet<string> seen = new();
            foreach ((string id, Snapshot s) in newestFirst)
            {
                if (count != Unlimited && seen.Count >= count) break;
                if (seen.Add(bucket(s.Time.ToLocalTime()))) kept.Add(id);
            }
        }
    }
}
