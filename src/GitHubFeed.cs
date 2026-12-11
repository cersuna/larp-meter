using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace UsageWidget
{
    sealed class GitHubDay
    {
        public DateTime Date;
        public int Count;
        public int Level; // 0 (none) .. 4, GitHub's own quartiles
    }

    sealed class GitHubCommit
    {
        public string Repo;
        public string Message;
        public string Url;
        public DateTime When; // UTC
    }

    /// <summary>
    /// The signed-in GitHub user's contribution calendar and latest commits, fetched through the GitHub CLI
    /// (<c>gh api graphql</c>), so the widget never handles a GitHub token itself. Lives on the UI thread.
    /// </summary>
    sealed class GitHubFeed
    {
        static readonly TimeSpan Every = TimeSpan.FromMinutes(10);
        public const int CommitsShown = 3;

        // No double quotes anywhere: it's passed as one command-line argument.
        const string Query = "query { viewer { login contributionsCollection { contributionCalendar { totalContributions "
            + "weeks { contributionDays { date contributionCount contributionLevel } } } } "
            + "repositories(first: 10, orderBy: {field: PUSHED_AT, direction: DESC}, ownerAffiliations: [OWNER, COLLABORATOR, ORGANIZATION_MEMBER]) "
            + "{ nodes { name defaultBranchRef { target { ... on Commit { history(first: 10) { nodes { messageHeadline committedDate url "
            + "author { user { login } } } } } } } } } } }";

        public string Login;
        public int Total;
        public List<List<GitHubDay>> Weeks;  // oldest first, Sunday-first like github.com; null until loaded
        public List<GitHubCommit> Commits = new List<GitHubCommit>();
        public string Error;
        public bool AuthProblem;
        public DateTime? UpdatedAt;
        public bool Busy { get; private set; }
        DateTime nextDue = DateTime.MinValue;
        int failures;

        public event Action Updated;

        public void Tick()
        {
            if (!Busy && DateTime.UtcNow >= nextDue) _ = FetchAsync();
        }

        public void RefreshNow()
        {
            nextDue = DateTime.MinValue;
            Tick();
        }

        async Task FetchAsync()
        {
            Busy = true;
            Updated?.Invoke();
            try
            {
                object data = await Task.Run(() => Json.Parse(RunGh()));
                Apply(Json.Get(data, "data", "viewer") ?? throw new SourceException("GitHub sent an unexpected reply."));
                Error = null;
                AuthProblem = false;
                failures = 0;
                UpdatedAt = DateTime.UtcNow;
                nextDue = DateTime.UtcNow + Every;
            }
            catch (Exception ex)
            {
                var problem = ex as SourceException;
                Error = problem?.Message ?? (ex is FormatException ? "GitHub sent an unreadable reply." : "Unexpected error: " + ex.Message);
                AuthProblem = problem?.AuthProblem == true;
                failures++;
                nextDue = DateTime.UtcNow + (AuthProblem ? Every : TimeSpan.FromMinutes(Math.Min(30, Math.Pow(2, Math.Min(failures, 5)))));
            }
            finally
            {
                Busy = false;
                Updated?.Invoke();
            }
        }

        void Apply(object viewer)
        {
            Login = Json.Str(Json.Get(viewer, "login"));
            object calendar = Json.Get(viewer, "contributionsCollection", "contributionCalendar");
            Total = (int)(Json.Num(Json.Get(calendar, "totalContributions")) ?? 0);

            var weeks = new List<List<GitHubDay>>();
            foreach (object week in Json.Arr(Json.Get(calendar, "weeks")))
            {
                var days = new List<GitHubDay>();
                foreach (object day in Json.Arr(Json.Get(week, "contributionDays")))
                    if (DateTime.TryParseExact(Json.Str(Json.Get(day, "date")), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date))
                        days.Add(new GitHubDay
                        {
                            Date = date,
                            Count = (int)(Json.Num(Json.Get(day, "contributionCount")) ?? 0),
                            Level = LevelOf(Json.Str(Json.Get(day, "contributionLevel"))),
                        });
                if (days.Count > 0) weeks.Add(days);
            }

            // Latest commits across your most recently pushed repos, yours only (some repos have other authors).
            var commits = new List<GitHubCommit>();
            foreach (object repo in Json.Arr(Json.Get(viewer, "repositories", "nodes")))
                foreach (object commit in Json.Arr(Json.Get(repo, "defaultBranchRef", "target", "history", "nodes")))
                {
                    string author = Json.Str(Json.Get(commit, "author", "user", "login"));
                    DateTime? when = Json.Time(Json.Get(commit, "committedDate"));
                    if (when.HasValue && author != null && author.Equals(Login, StringComparison.OrdinalIgnoreCase))
                        commits.Add(new GitHubCommit
                        {
                            Repo = Json.Str(Json.Get(repo, "name")),
                            Message = Json.Str(Json.Get(commit, "messageHeadline")) ?? "",
                            Url = Json.Str(Json.Get(commit, "url")),
                            When = when.Value,
                        });
                }

            Weeks = weeks.Count > 0 ? weeks : null;
            Commits = commits.GroupBy(c => c.Url).Select(c => c.First()).OrderByDescending(c => c.When).Take(CommitsShown).ToList();
        }

        static int LevelOf(string level)
        {
            switch (level)
            {
                case "FIRST_QUARTILE": return 1;
                case "SECOND_QUARTILE": return 2;
                case "THIRD_QUARTILE": return 3;
                case "FOURTH_QUARTILE": return 4;
                default: return 0;
            }
        }

        // ---- figures for the stats line ------------------------------------------------------

        IEnumerable<GitHubDay> Days => Weeks?.SelectMany(w => w) ?? Enumerable.Empty<GitHubDay>();

        public GitHubDay Today => Weeks?.Last().Last();

        public int ThisWeek => Weeks?.Last().Sum(d => d.Count) ?? 0;

        /// <summary>Days in a row with a contribution, ending today (or yesterday, if today has none yet).</summary>
        public int Streak
        {
            get
            {
                List<GitHubDay> days = Days.ToList();
                int i = days.Count - 1;
                if (i >= 0 && days[i].Count == 0) i--;
                int streak = 0;
                for (; i >= 0 && days[i].Count > 0; i--) streak++;
                return streak;
            }
        }

        // ---- GitHub CLI ----------------------------------------------------------------------

        static string RunGh()
        {
            string gh = FindGh() ?? throw new SourceException("Install the GitHub CLI (gh) and run: gh auth login", authProblem: true);
            var info = new ProcessStartInfo(gh, "api graphql -f \"query=" + Query + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetTempPath(),
            };
            info.EnvironmentVariables["GH_PROMPT_DISABLED"] = "1";
            info.EnvironmentVariables["GH_NO_UPDATE_NOTIFIER"] = "1";
            info.EnvironmentVariables["NO_COLOR"] = "1";

            using (Process process = Process.Start(info))
            {
                Task<string> output = process.StandardOutput.ReadToEndAsync();
                Task<string> errors = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(30000))
                {
                    try { process.Kill(); } catch { /* already gone */ }
                    throw new SourceException("GitHub didn't answer within 30 seconds.");
                }
                string error = errors.Result.Trim();
                if (process.ExitCode != 0)
                {
                    if (error.IndexOf("auth login", StringComparison.OrdinalIgnoreCase) >= 0
                        || error.IndexOf("not logged", StringComparison.OrdinalIgnoreCase) >= 0
                        || error.IndexOf("401", StringComparison.Ordinal) >= 0)
                        throw new SourceException("Sign in to the GitHub CLI: gh auth login", authProblem: true);
                    throw new SourceException("GitHub: " + (error.Length == 0 ? "gh exited with code " + process.ExitCode : error.Split('\n')[0]));
                }
                return output.Result;
            }
        }

        static string FindGh()
        {
            foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim().Trim('"'), "gh.exe");
                    if (dir.Trim().Length > 0 && File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { /* malformed PATH entry */ }
            }
            foreach (Environment.SpecialFolder root in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData })
            {
                string candidate = Path.Combine(Environment.GetFolderPath(root), root == Environment.SpecialFolder.ProgramFiles
                    ? @"GitHub CLI\gh.exe" : @"Programs\GitHub CLI\gh.exe");
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }
    }
}
