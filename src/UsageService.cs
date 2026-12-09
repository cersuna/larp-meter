using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace UsageWidget
{
    /// <summary>
    /// Owns the account list and polls each account on its own schedule. Lives on the UI thread:
    /// network work runs on the thread pool and results are applied back on the UI thread.
    /// </summary>
    sealed class UsageService
    {
        readonly Settings settings;
        DateTime nextDiscovery = DateTime.MinValue;

        public readonly List<AccountState> Accounts = new List<AccountState>();
        public bool Discovered { get; private set; }
        public event Action Changed;

        public UsageService(Settings settings) { this.settings = settings; }

        public IEnumerable<AccountState> Visible => Accounts.Where(a => !settings.IsHidden(a.Key));
        public bool Busy => Accounts.Any(a => a.InFlight);
        public DateTime? LastUpdated => Visible.Select(a => a.UpdatedAt).Where(t => t.HasValue).DefaultIfEmpty().Max();

        /// <summary>Looks for signed-in accounts again (cheap: a few small local files).</summary>
        public void Discover()
        {
            nextDiscovery = DateTime.UtcNow.AddMinutes(5);
            List<UsageSource> found;
            try { found = Discovery.FindAll(settings); }
            catch { return; }

            Dictionary<string, AccountState> existing = Accounts.ToDictionary(a => a.Key);
            var next = new List<AccountState>();
            foreach (UsageSource source in found)
            {
                if (existing.TryGetValue(source.Key, out AccountState state))
                {
                    state.Name = source.Name; // e.g. renamed in T3; keep the old source and its cached token
                    state.Source.Name = source.Name;
                    next.Add(state);
                }
                else next.Add(new AccountState { Source = source, Name = source.Name });
            }

            bool changed = !Discovered || next.Count != Accounts.Count || next.Where((a, i) => !ReferenceEquals(a, Accounts[i])).Any();
            Accounts.Clear();
            Accounts.AddRange(next);
            Discovered = true;
            if (changed) Changed?.Invoke();
        }

        /// <summary>Called by the UI timer: starts any fetch that is due.</summary>
        public void Tick()
        {
            if (DateTime.UtcNow >= nextDiscovery) Discover();
            foreach (AccountState account in Accounts.ToList())
                if (!account.InFlight && DateTime.UtcNow >= account.NextDue && !settings.IsHidden(account.Key))
                    _ = FetchAsync(account);
        }

        public void RefreshNow()
        {
            Discover();
            foreach (AccountState account in Accounts) account.NextDue = DateTime.MinValue;
            Tick();
        }

        /// <summary>After sleep or a settings change: check everything again shortly.</summary>
        public void RefreshSoon(TimeSpan delay)
        {
            foreach (AccountState account in Accounts) account.NextDue = DateTime.UtcNow + delay;
        }

        async Task FetchAsync(AccountState account)
        {
            account.InFlight = true;
            Changed?.Invoke();
            try
            {
                Snapshot snapshot = await Task.Run(() => account.Source.FetchAsync());
                account.Windows = snapshot.Windows;
                account.Plan = snapshot.Plan ?? account.Plan;
                account.Error = null;
                account.AuthProblem = false;
                account.Failures = 0;
                account.UpdatedAt = DateTime.UtcNow;
                account.NextDue = DateTime.UtcNow.AddSeconds(settings.RefreshSeconds);
            }
            catch (Exception ex)
            {
                var problem = ex as SourceException;
                account.Failures++;
                account.Error = problem?.Message ?? (ex is FormatException ? "The service sent an unreadable reply." : "Unexpected error: " + ex.Message);
                account.AuthProblem = problem?.AuthProblem == true;
                TimeSpan delay = problem?.RetryAfter
                    ?? (account.AuthProblem
                        ? TimeSpan.FromSeconds(Math.Max(settings.RefreshSeconds, 120))
                        : TimeSpan.FromSeconds(Math.Min(600, 15 * Math.Pow(2, Math.Min(account.Failures - 1, 6)))));
                account.NextDue = DateTime.UtcNow + delay;
            }
            finally
            {
                account.InFlight = false;
                Changed?.Invoke();
                if (!Busy) Native.TrimMemory();
            }
        }
    }
}
