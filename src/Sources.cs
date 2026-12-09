using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace UsageWidget
{
    /// <summary>One signed-in account that can report its plan limits.</summary>
    abstract class UsageSource
    {
        public string Key { get; protected set; }
        public Provider Provider { get; protected set; }
        public string Name { get; set; }       // label shown when a provider has several accounts
        public string Location { get; protected set; }

        public abstract Task<Snapshot> FetchAsync();

        protected static string WindowLabel(double minutes)
        {
            if (Math.Abs(minutes - 300) < 1) return "Session";
            if (Math.Abs(minutes - 10080) < 1) return "Weekly";
            if (minutes < 1440) return $"{Math.Round(minutes / 60)}h";
            return $"{Math.Round(minutes / 1440)}d";
        }

        protected static string Title(string value) =>
            string.IsNullOrEmpty(value) ? value : char.ToUpperInvariant(value[0]) + value.Substring(1).Replace('_', ' ');
    }

    // ---------------------------------------------------------------------------------------
    // Claude: the OAuth login Claude Code keeps in <config dir>/.credentials.json.
    // The widget never writes the login itself. While the token is valid it calls the usage endpoint
    // directly (cheap). When it has expired, e.g. a second account you haven't used today, it asks
    // Claude Code to report usage, which renews the token with Claude Code's own locking.
    // ---------------------------------------------------------------------------------------
    sealed class ClaudeSource : UsageSource
    {
        static readonly TimeSpan CliRetry = TimeSpan.FromMinutes(10);
        readonly string dir;
        DateTime nextCliAttempt = DateTime.MinValue;

        public ClaudeSource(string dir)
        {
            this.dir = dir;
            Provider = Provider.Claude;
            Key = "claude:" + dir.ToLowerInvariant();
            Location = dir;
        }

        public override async Task<Snapshot> FetchAsync()
        {
            string credentialsPath = Path.Combine(dir, ".credentials.json");
            if (!File.Exists(credentialsPath)) throw new SourceException("Not signed in to Claude Code.", authProblem: true);

            object oauth = Json.Get(Json.Parse(Files.ReadShared(credentialsPath)), "claudeAiOauth");
            string token = Json.Str(Json.Get(oauth, "accessToken"));
            if (string.IsNullOrEmpty(token)) throw new SourceException("Not signed in to Claude Code.", authProblem: true);

            var snapshot = new Snapshot { Plan = PlanName(Json.Str(Json.Get(oauth, "subscriptionType")), Json.Str(Json.Get(oauth, "rateLimitTier"))) };
            double? expiresAt = Json.Num(Json.Get(oauth, "expiresAt"));
            bool expired = expiresAt.HasValue
                && DateTimeOffset.FromUnixTimeMilliseconds((long)expiresAt.Value).UtcDateTime <= DateTime.UtcNow.AddSeconds(30);

            object root = null;
            if (!expired)
            {
                HttpResult result = await Http.SendAsync("GET", "https://api.anthropic.com/api/oauth/usage",
                    new Dictionary<string, string>
                    {
                        ["Authorization"] = "Bearer " + token,
                        ["anthropic-beta"] = "oauth-2025-04-20",
                    }, userAgent: "claude-code/2.1.273").ConfigureAwait(false);
                if (result.Status != 401) root = Json.Parse(result.Ensure("Claude").Body);
            }
            if (root == null)
            {
                if (DateTime.UtcNow < nextCliAttempt)
                    throw new SourceException("Login token expired. Asking Claude Code to renew it again shortly.", authProblem: true);
                nextCliAttempt = DateTime.UtcNow + CliRetry;
                root = await ClaudeCli.GetRateLimitsAsync(dir).ConfigureAwait(false);
            }

            ReadLimits(snapshot, root);
            if (snapshot.Windows.Count == 0) throw new SourceException("Claude returned no plan limits.");
            return snapshot;
        }

        /// <summary>Same shape from the usage endpoint and from Claude Code's get_usage reply.</summary>
        static void ReadLimits(Snapshot snapshot, object root)
        {
            // Newer responses list every limit in "limits" (session, weekly, per-model weekly).
            foreach (object limit in Json.Arr(Json.Get(root, "limits")))
            {
                double? percent = Json.Num(Json.Get(limit, "percent_precise")) ?? Json.Num(Json.Get(limit, "percent"));
                if (!percent.HasValue) continue;
                string kind = Json.Str(Json.Get(limit, "kind")) ?? "";
                string model = Json.Str(Json.Get(limit, "scope", "model", "display_name"));
                DateTime? resets = Json.Time(Json.Get(limit, "resets_at"));
                switch (kind)
                {
                    case "session": Add(snapshot, "Session", "Session (5-hour)", percent.Value, resets, 300); break;
                    case "weekly_all": Add(snapshot, "Weekly", "Weekly (all models)", percent.Value, resets, 10080); break;
                    case "weekly_scoped":
                        Add(snapshot, (model ?? "Model") + " weekly", "Weekly · " + (model ?? "model limit"), percent.Value, resets, 10080);
                        break;
                    default:
                        string label = Title(kind) + (model != null ? " · " + model : "");
                        Add(snapshot, label, label, percent.Value, resets, null);
                        break;
                }
            }

            // Older responses: fixed fields only.
            if (snapshot.Windows.Count == 0)
            {
                AddLegacy(snapshot, root, "five_hour", "Session", "Session (5-hour)", 300);
                AddLegacy(snapshot, root, "seven_day", "Weekly", "Weekly (all models)", 10080);
                AddLegacy(snapshot, root, "seven_day_opus", "Opus weekly", "Weekly · Opus", 10080);
                AddLegacy(snapshot, root, "seven_day_sonnet", "Sonnet weekly", "Weekly · Sonnet", 10080);
            }
        }

        /// <summary>Who this login belongs to: account id, email, and when the login file last changed.</summary>
        public static (string accountId, string email, DateTime written) ReadIdentity(string dir, string home)
        {
            string accountId = null, email = null;
            DateTime written = DateTime.MinValue;
            try
            {
                string credentials = Path.Combine(dir, ".credentials.json");
                written = File.GetLastWriteTimeUtc(credentials);
                accountId = Json.Str(Json.Get(Json.Parse(Files.ReadShared(credentials)), "claudeAiOauth", "accountUuid"));
            }
            catch { /* unreadable: treat as unique */ }
            try
            {
                // Claude Code keeps account details in <config dir>/.claude.json, or ~/.claude.json for the default dir.
                string config = Path.Combine(dir, ".claude.json");
                if (!File.Exists(config) && string.Equals(dir, Path.Combine(home, ".claude"), StringComparison.OrdinalIgnoreCase))
                    config = Path.Combine(home, ".claude.json");
                if (File.Exists(config))
                {
                    object account = Json.Get(Json.Parse(Files.ReadShared(config)), "oauthAccount");
                    email = Json.Str(Json.Get(account, "emailAddress"));
                    accountId = accountId ?? Json.Str(Json.Get(account, "accountUuid"));
                }
            }
            catch { /* no label */ }
            return (accountId, email, written);
        }

        static void AddLegacy(Snapshot s, object root, string field, string label, string full, int minutes)
        {
            object window = Json.Get(root, field);
            double? used = Json.Num(Json.Get(window, "utilization"));
            if (used.HasValue) Add(s, label, full, used.Value, Json.Time(Json.Get(window, "resets_at")), minutes);
        }

        static void Add(Snapshot s, string label, string full, double used, DateTime? resets, int? minutes) =>
            s.Windows.Add(new LimitWindow { Label = label, FullLabel = full, UsedPercent = used, ResetsAt = resets, WindowMinutes = minutes });

        static string PlanName(string subscription, string tier)
        {
            if (string.IsNullOrEmpty(subscription)) return null;
            string plan = Title(subscription);
            var multiplier = System.Text.RegularExpressions.Regex.Match(tier ?? "", @"_(\d+x)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return multiplier.Success ? plan + " " + multiplier.Groups[1].Value.ToLowerInvariant() : plan;
        }
    }

    // ---------------------------------------------------------------------------------------
    // Asks Claude Code for an account's usage the way the Agent SDK (and T3) does: start the CLI in
    // stream-json mode, send initialize + get_usage, read the reply, exit. No prompt is ever sent,
    // so no model request is made. Only used when a login has expired; takes about a second.
    // ---------------------------------------------------------------------------------------
    static class ClaudeCli
    {
        const string Arguments = "-p --input-format stream-json --output-format stream-json --verbose"
            + " --strict-mcp-config --no-session-persistence --setting-sources project";

        public static Task<object> GetRateLimitsAsync(string configDir) => Task.Run(() => GetRateLimits(configDir));

        // Plain synchronous pipe I/O on a pool thread: .NET Framework's async-over-sync pipe reads can't be
        // timed out reliably. A watchdog kills the CLI if it hangs, which ends the blocking read.
        static object GetRateLimits(string configDir)
        {
            string exe = FindExecutable();
            if (exe == null)
                throw new SourceException("Login token expired, and Claude Code (claude.exe) wasn't found to renew it.", authProblem: true);

            // An empty working folder, no MCP servers and no user/project settings: no plugins or hooks run.
            string cwd = Path.Combine(Settings.Folder, "claude-probe");
            Directory.CreateDirectory(cwd);
            var info = new System.Diagnostics.ProcessStartInfo(exe, Arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = cwd,
                StandardOutputEncoding = Encoding.UTF8,
            };
            // Claude Code itself never sets CLAUDE_CONFIG_DIR for the default folder: with it set, it would look
            // for ~/.claude/.claude.json instead of ~/.claude.json and treat the account as a fresh install.
            string defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
            if (string.Equals(configDir.TrimEnd('\\', '/'), defaultDir, StringComparison.OrdinalIgnoreCase))
                info.EnvironmentVariables.Remove("CLAUDE_CONFIG_DIR");
            else
                info.EnvironmentVariables["CLAUDE_CONFIG_DIR"] = configDir;

            using (var process = System.Diagnostics.Process.Start(info))
            {
                bool timedOut = false;
                using (new System.Threading.Timer(_ =>
                {
                    timedOut = true;
                    try { process.Kill(); } catch { /* already exited */ }
                }, null, 30000, System.Threading.Timeout.Infinite))
                {
                    process.ErrorDataReceived += (s, e) => { }; // drain stderr so the CLI never blocks on it
                    process.BeginErrorReadLine();
                    try
                    {
                        process.StandardInput.WriteLine("{\"type\":\"control_request\",\"request_id\":\"init\",\"request\":{\"subtype\":\"initialize\"}}");
                        process.StandardInput.WriteLine("{\"type\":\"control_request\",\"request_id\":\"usage\",\"request\":{\"subtype\":\"get_usage\",\"skip_behaviors\":true}}");
                        process.StandardInput.Flush();

                        string line;
                        while ((line = process.StandardOutput.ReadLine()) != null)
                        {
                            if (!line.StartsWith("{") || line.IndexOf("control_response", StringComparison.Ordinal) < 0) continue;
                            object response;
                            try { response = Json.Get(Json.Parse(line), "response"); }
                            catch (FormatException) { continue; }
                            string id = Json.Str(Json.Get(response, "request_id"));
                            if (id != "init" && id != "usage") continue;
                            if (Json.Str(Json.Get(response, "subtype")) == "error")
                                throw new SourceException("Claude Code couldn't renew this login. Sign in again: "
                                    + (Json.Str(Json.Get(response, "error")) ?? "unknown error"), authProblem: true);
                            if (id != "usage") continue;

                            object body = Json.Get(response, "response");
                            if (Json.Bool(Json.Get(body, "rate_limits_available")) == false)
                                throw new SourceException("Claude Code reports no plan limits for this login. If it was signed out, sign in again.", authProblem: true);
                            return Json.Get(body, "rate_limits") ?? throw new SourceException("Claude Code returned no plan limits.");
                        }
                    }
                    catch (IOException) { /* the CLI went away; reported below */ }
                    finally
                    {
                        // Closing stdin lets the CLI exit normally and clean up after itself.
                        try
                        {
                            process.StandardInput.Close();
                            if (!process.WaitForExit(5000)) process.Kill();
                        }
                        catch { /* already exited */ }
                    }
                }
                throw new SourceException(timedOut ? "Claude Code took too long to report usage." : "Claude Code exited without reporting usage.");
            }
        }

        static string FindExecutable()
        {
            var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
                .Select(f => f.Trim().Trim('"')).Where(f => f.Length > 0).ToList();
            folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"));
            foreach (string folder in folders)
            {
                try
                {
                    string candidate = Path.Combine(folder, "claude.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { /* malformed PATH entry */ }
            }
            return null;
        }
    }

    // ---------------------------------------------------------------------------------------
    // Codex: the ChatGPT login the Codex CLI keeps in <CODEX_HOME>/auth.json. Read-only.
    // ---------------------------------------------------------------------------------------
    sealed class CodexSource : UsageSource
    {
        readonly string dir;

        public CodexSource(string dir)
        {
            this.dir = dir;
            Provider = Provider.Codex;
            Key = "codex:" + dir.ToLowerInvariant();
            Location = dir;
        }

        public override async Task<Snapshot> FetchAsync()
        {
            string authPath = Path.Combine(dir, "auth.json");
            if (!File.Exists(authPath)) throw new SourceException("Not signed in to Codex.", authProblem: true);

            object auth = Json.Parse(Files.ReadShared(authPath));
            string token = Json.Str(Json.Get(auth, "tokens", "access_token"));
            string accountId = Json.Str(Json.Get(auth, "tokens", "account_id"));
            if (string.IsNullOrEmpty(token))
            {
                throw new SourceException(Json.Str(Json.Get(auth, "OPENAI_API_KEY")) != null
                    ? "Codex uses an API key, which has no plan limits."
                    : "Not signed in to Codex.", authProblem: true);
            }
            DateTime? expires = JwtExpiry(token);
            if (expires.HasValue && expires.Value <= DateTime.UtcNow)
                throw new SourceException("Login token expired. Codex renews it the next time it runs.", authProblem: true);

            var headers = new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer " + token,
                ["OpenAI-Beta"] = "codex-1",
                ["Originator"] = "Codex Desktop",
            };
            if (!string.IsNullOrEmpty(accountId)) headers["Chatgpt-Account-Id"] = accountId;

            HttpResult result = (await Http.SendAsync("GET", "https://chatgpt.com/backend-api/wham/usage", headers,
                userAgent: "codex_cli_rs").ConfigureAwait(false)).Ensure("ChatGPT");

            object root = Json.Parse(result.Body);
            var snapshot = new Snapshot
            {
                Plan = Title(Json.Str(Json.Get(root, "plan_type"))),
                AccountName = Json.Str(Json.Get(root, "email")),
            };
            AddWindow(snapshot, Json.Get(root, "rate_limit", "primary_window"), null);
            AddWindow(snapshot, Json.Get(root, "rate_limit", "secondary_window"), null);
            foreach (object extra in Json.Arr(Json.Get(root, "additional_rate_limits")))
            {
                string prefix = Json.Str(Json.Get(extra, "limit_name")) ?? Json.Str(Json.Get(extra, "metered_feature"));
                AddWindow(snapshot, Json.Get(extra, "rate_limit", "primary_window"), prefix);
                AddWindow(snapshot, Json.Get(extra, "rate_limit", "secondary_window"), prefix);
            }
            if (snapshot.Windows.Count == 0) throw new SourceException("ChatGPT returned no Codex limits.");
            return snapshot;
        }

        static void AddWindow(Snapshot s, object window, string prefix)
        {
            double? used = Json.Num(Json.Get(window, "used_percent"));
            if (!used.HasValue) return;
            double? seconds = Json.Num(Json.Get(window, "limit_window_seconds"));
            double? resetAt = Json.Num(Json.Get(window, "reset_at"));
            double? resetAfter = Json.Num(Json.Get(window, "reset_after_seconds"));
            DateTime? resets = resetAt.HasValue ? DateTimeOffset.FromUnixTimeSeconds((long)resetAt.Value).UtcDateTime
                : resetAfter.HasValue ? DateTime.UtcNow.AddSeconds(resetAfter.Value) : (DateTime?)null;
            string label = seconds.HasValue ? WindowLabel(seconds.Value / 60) : "Limit";
            string full = label == "Session" ? "Session (5-hour)" : label;
            if (prefix != null) { label = prefix + " " + label.ToLowerInvariant(); full = prefix + " · " + full; }
            s.Windows.Add(new LimitWindow
            {
                Label = label,
                FullLabel = full,
                UsedPercent = used.Value,
                ResetsAt = resets,
                WindowMinutes = seconds.HasValue ? (int?)(int)Math.Round(seconds.Value / 60) : null,
            });
        }

        static DateTime? JwtExpiry(string jwt)
        {
            try
            {
                string[] parts = jwt.Split('.');
                if (parts.Length < 2) return null;
                string payload = parts[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
                double? exp = Json.Num(Json.Get(Json.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload))), "exp"));
                return exp.HasValue ? DateTimeOffset.FromUnixTimeSeconds((long)exp.Value).UtcDateTime : (DateTime?)null;
            }
            catch { return null; }
        }
    }

    // ---------------------------------------------------------------------------------------
    // Antigravity: the Google login T3 Code stores per provider instance. Google refresh tokens
    // don't rotate, so refreshing an access token here can't sign T3 out.
    // ---------------------------------------------------------------------------------------
    sealed class AntigravitySource : UsageSource
    {
        static readonly string[] Endpoints = { "https://cloudcode-pa.googleapis.com", "https://daily-cloudcode-pa.googleapis.com" };
        const string UserAgent = "antigravity/hub/2.24.0 (aidev_client; os_type=windows; arch=amd64; cl=963137146)";

        readonly string profileDir;
        string accessToken, tokenFingerprint;
        DateTime tokenExpiry;

        public AntigravitySource(string profileDir, string instanceId, string displayName)
        {
            this.profileDir = profileDir;
            Provider = Provider.Antigravity;
            Key = "antigravity:" + instanceId;
            Name = displayName;
            Location = profileDir;
        }

        public override async Task<Snapshot> FetchAsync()
        {
            string tokenPath = Path.Combine(profileDir, "antigravity-acp", "acp_token.json");
            if (!File.Exists(tokenPath)) throw new SourceException("Not signed in. Sign in with Google in T3 Code.", authProblem: true);

            object file = Json.Parse(Files.ReadShared(tokenPath));
            string clientId = Json.Str(Json.Get(file, "client_id"));
            string clientSecret = Json.Str(Json.Get(file, "client_secret"));
            string refreshToken = Json.Str(Json.Get(file, "refresh_token"));
            string project = Json.Str(Json.Get(file, "project_id"));
            if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(refreshToken))
                throw new SourceException("Antigravity login is incomplete. Sign in again in T3 Code.", authProblem: true);

            string fingerprint = clientId + "\0" + refreshToken + "\0" + project;
            if (accessToken == null || fingerprint != tokenFingerprint || DateTime.UtcNow >= tokenExpiry)
                await RefreshAccessToken(clientId, clientSecret, refreshToken, fingerprint).ConfigureAwait(false);

            string body = string.IsNullOrEmpty(project) ? "{}" : "{\"project\":" + Json.Quote(project) + "}";
            var snapshot = new Snapshot();
            List<LimitWindow> windows = await Query("retrieveUserQuotaSummary", body, SummaryWindows).ConfigureAwait(false);
            if (windows.Count == 0) windows = await Query("fetchAvailableModels", body, (root, _) => ModelWindows(root)).ConfigureAwait(false);
            if (windows.Count == 0) throw new SourceException("Antigravity returned no quota information.");
            snapshot.Windows.AddRange(windows);
            return snapshot;
        }

        async Task RefreshAccessToken(string clientId, string clientSecret, string refreshToken, string fingerprint)
        {
            string form = "client_id=" + Uri.EscapeDataString(clientId)
                + "&client_secret=" + Uri.EscapeDataString(clientSecret ?? "")
                + "&refresh_token=" + Uri.EscapeDataString(refreshToken)
                + "&grant_type=refresh_token";
            HttpResult result = await Http.SendAsync("POST", "https://oauth2.googleapis.com/token", null, form,
                "application/x-www-form-urlencoded").ConfigureAwait(false);
            if (result.Status == 400 || result.Status == 401)
                throw new SourceException("Google sign-in expired. Sign in to Antigravity again in T3 Code.", authProblem: true);
            object root = Json.Parse(result.Ensure("Google").Body);
            accessToken = Json.Str(Json.Get(root, "access_token"));
            double expiresIn = Json.Num(Json.Get(root, "expires_in")) ?? 3600;
            tokenExpiry = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 120));
            tokenFingerprint = fingerprint;
            if (string.IsNullOrEmpty(accessToken)) throw new SourceException("Google did not return an access token.");
        }

        /// <summary>Queries both Cloud Code endpoints like T3 does, keeping the highest usage per window.</summary>
        async Task<List<LimitWindow>> Query(string operation, string body, Func<object, DateTime, List<LimitWindow>> parse)
        {
            var tasks = Endpoints.Select(async endpoint =>
            {
                DateTime requestedAt = DateTime.UtcNow;
                HttpResult r = await Http.SendAsync("POST", endpoint + "/v1internal:" + operation,
                    new Dictionary<string, string> { ["Authorization"] = "Bearer " + accessToken },
                    body, "application/json", UserAgent).ConfigureAwait(false);
                return (result: r, requestedAt);
            }).ToList();

            var merged = new Dictionary<string, LimitWindow>();
            SourceException firstError = null;
            foreach (var task in tasks)
            {
                try
                {
                    var (result, requestedAt) = await task.ConfigureAwait(false);
                    if (result.Status == 401) accessToken = null; // force a token refresh next time
                    foreach (LimitWindow w in parse(Json.Parse(result.Ensure("Antigravity").Body), requestedAt))
                        if (!merged.TryGetValue(w.FullLabel, out LimitWindow prev) || w.UsedPercent > prev.UsedPercent)
                            merged[w.FullLabel] = w;
                }
                catch (SourceException ex) { firstError = firstError ?? ex; }
                catch (FormatException) { firstError = firstError ?? new SourceException("Antigravity sent an unreadable reply."); }
            }
            if (merged.Count == 0 && firstError != null) throw firstError;
            return merged.Values.OrderBy(w => w.Order).ToList();
        }

        static List<LimitWindow> SummaryWindows(object root, DateTime requestedAt)
        {
            var windows = new List<LimitWindow>();
            List<object> groups = Json.Arr(Json.Get(root, "groups"));
            if (!groups.Any(g => Json.Arr(Json.Get(g, "buckets")).Count > 0))
                groups = new List<object> { new Dictionary<string, object> { ["buckets"] = Json.Get(root, "buckets") } };

            int groupIndex = 0;
            foreach (object group in groups)
            {
                groupIndex++;
                string groupName = Json.Str(Json.Get(group, "displayName"))?.Trim();
                foreach (object bucket in Json.Arr(Json.Get(group, "buckets")))
                {
                    if (Json.Bool(Json.Get(bucket, "disabled")) == true) continue;
                    double? remaining = Json.Num(Json.Get(bucket, "remainingFraction"));
                    if (!remaining.HasValue) continue;
                    string id = Json.Str(Json.Get(bucket, "bucketId")) ?? "";
                    string window = Json.Str(Json.Get(bucket, "window"));
                    string family = id.StartsWith("gemini-argon-") ? (string.IsNullOrEmpty(groupName) ? "Gemini Argon" : groupName)
                        : id.StartsWith("gemini-") ? "Gemini"
                        : id.StartsWith("3p-") ? "Claude/GPT"
                        : (string.IsNullOrEmpty(groupName) ? id : groupName);
                    bool weekly = window == "weekly", session = window == "5h";
                    int? minutes = weekly ? 10080 : session ? 300 : (int?)null;
                    DateTime? resets = Json.Time(Json.Get(bucket, "resetTime"));

                    // A full bucket whose reset sits exactly one window ahead hasn't started yet: no real reset time.
                    if (remaining.Value >= 1 && Json.Get(bucket, "description") == null && minutes.HasValue && resets.HasValue
                        && Math.Abs((resets.Value - requestedAt).TotalMinutes - minutes.Value) <= 1)
                        resets = null;

                    string suffix = weekly ? "weekly" : session ? "5h" : (Json.Str(Json.Get(bucket, "displayName"))?.Trim() ?? "quota");
                    windows.Add(new LimitWindow
                    {
                        Label = family + " " + suffix,
                        FullLabel = family + " · " + (weekly ? "Weekly" : session ? "5-hour" : suffix),
                        UsedPercent = (1 - Math.Max(0, Math.Min(1, remaining.Value))) * 100,
                        ResetsAt = resets,
                        WindowMinutes = minutes,
                        Order = groupIndex * 10 + (session ? 0 : weekly ? 1 : 2), // 5-hour before weekly, like the other providers
                    });
                }
            }
            return windows;
        }

        /// <summary>Older accounts only expose per-model quotas.</summary>
        static List<LimitWindow> ModelWindows(object root)
        {
            var best = new Dictionary<string, LimitWindow>();
            if (!(Json.Get(root, "models") is Dictionary<string, object> models)) return new List<LimitWindow>();
            foreach (var entry in models)
            {
                string provider = Json.Str(Json.Get(entry.Value, "modelProvider")) ?? "";
                string family = provider == "MODEL_PROVIDER_GOOGLE" || entry.Key.StartsWith("gemini-") ? "Gemini"
                    : provider == "MODEL_PROVIDER_ANTHROPIC" || entry.Key.StartsWith("claude-") ? "Claude"
                    : provider == "MODEL_PROVIDER_OPENAI" || entry.Key.StartsWith("gpt-") ? "GPT" : null;
                if (family == null) continue;
                foreach (var (field, weekly) in new[] { ("quotaInfo", false), ("weeklyQuotaInfo", true) })
                {
                    double? remaining = Json.Num(Json.Get(entry.Value, field, "remainingFraction"));
                    if (!remaining.HasValue) continue;
                    var w = new LimitWindow
                    {
                        Label = family + (weekly ? " weekly" : " quota"),
                        FullLabel = family + (weekly ? " · Weekly" : " · Reported quota"),
                        UsedPercent = (1 - Math.Max(0, Math.Min(1, remaining.Value))) * 100,
                        ResetsAt = Json.Time(Json.Get(entry.Value, field, "resetTime")),
                        WindowMinutes = weekly ? 10080 : (int?)null,
                    };
                    if (!best.TryGetValue(w.FullLabel, out LimitWindow prev) || w.UsedPercent > prev.UsedPercent) best[w.FullLabel] = w;
                }
            }
            return best.Values.ToList();
        }
    }

    // ---------------------------------------------------------------------------------------
    // Finds every signed-in account on this PC, including the provider instances set up in T3 Code.
    // ---------------------------------------------------------------------------------------
    static class Discovery
    {
        sealed class T3Instance
        {
            public string Id, Driver, DisplayName, HomePath;
            public bool Enabled = true;
            public Dictionary<string, string> Env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        public static List<UsageSource> FindAll(Settings settings)
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string t3Data = Path.Combine(Files.ExpandHome(settings.T3Dir) ?? Path.Combine(home, ".t3"), "userdata");
            List<T3Instance> instances = ReadT3Instances(Path.Combine(t3Data, "settings.json"));
            var sources = new List<UsageSource>();

            // Codex accounts
            var codexDirs = new List<string> { Environment.GetEnvironmentVariable("CODEX_HOME"), Path.Combine(home, ".codex") };
            codexDirs.AddRange(Settings.SplitList(settings.CodexDirs));
            foreach (T3Instance i in instances.Where(i => i.Driver == "codex" && i.Enabled))
                codexDirs.Add(i.HomePath ?? (i.Env.TryGetValue("CODEX_HOME", out string v) ? v : null));
            foreach (string dir in DistinctDirs(codexDirs).Where(d => File.Exists(Path.Combine(d, "auth.json"))))
                sources.Add(new CodexSource(dir));

            sources.AddRange(FindClaude(settings, instances, home));

            // Antigravity accounts: T3 keeps each instance's profile in providers/antigravity/<sha256(instance id)>.
            var antigravity = instances.Where(i => i.Driver == "antigravity" && i.Enabled).ToList();
            if (!instances.Any(i => i.Id == "antigravity"))
                antigravity.Insert(0, new T3Instance { Id = "antigravity", Driver = "antigravity", DisplayName = "Antigravity" });
            foreach (T3Instance i in antigravity)
            {
                string profile = Path.Combine(t3Data, "providers", "antigravity", Sha256Hex(i.Id));
                if (File.Exists(Path.Combine(profile, "antigravity-acp", "acp_token.json")))
                    sources.Add(new AntigravitySource(profile, i.Id, i.DisplayName ?? i.Id));
            }

            // Label accounts only where a provider has several.
            foreach (var group in sources.GroupBy(s => s.Provider).Where(g => g.Count() > 1 && g.Key == Provider.Codex))
                foreach (UsageSource s in group)
                    s.Name = s.Name ?? FolderLabel(s.Location);

            return sources;
        }

        /// <summary>
        /// Claude accounts: the default folder, CLAUDE_CONFIG_DIR, folders listed in claude_dirs (the
        /// add-claude-account script adds them there) and Claude instances set up in T3 Code.
        /// </summary>
        static List<UsageSource> FindClaude(Settings settings, List<T3Instance> instances, string home)
        {
            var candidates = new List<(string dir, string label)>
            {
                (Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"), null),
                (Path.Combine(home, ".claude"), null),
            };
            candidates.AddRange(Settings.SplitList(settings.ClaudeDirs).Select(d => (d, (string)null)));
            foreach (T3Instance i in instances.Where(i => i.Driver == "claudeAgent" && i.Enabled))
            {
                string dir = i.HomePath ?? (i.Env.TryGetValue("CLAUDE_CONFIG_DIR", out string v) ? v : null);
                string label = string.Equals(i.DisplayName, "Claude", StringComparison.OrdinalIgnoreCase) ? null : i.DisplayName;
                candidates.Add((dir, label));
            }

            // One entry per folder; a T3 name wins over no name.
            var folders = new List<(string dir, string label)>();
            foreach (var (raw, label) in candidates)
            {
                string dir = Files.ExpandHome(raw)?.TrimEnd('\\', '/');
                if (dir == null) continue;
                int existing = folders.FindIndex(f => string.Equals(f.dir, dir, StringComparison.OrdinalIgnoreCase));
                if (existing >= 0) { if (folders[existing].label == null && label != null) folders[existing] = (dir, label); }
                else if (File.Exists(Path.Combine(dir, ".credentials.json"))) folders.Add((dir, label));
            }

            // One entry per account. A copied folder (e.g. a backup) can share the live login's refresh
            // token, so only the most recently written copy is shown and ever renewed.
            var accounts = new List<(string dir, string label, string id, string email, DateTime written)>();
            foreach (var (dir, label) in folders)
            {
                var (id, email, written) = ClaudeSource.ReadIdentity(dir, home);
                int same = id == null ? -1 : accounts.FindIndex(a => a.id == id);
                if (same < 0) accounts.Add((dir, label, id, email, written));
                else if (written > accounts[same].written) accounts[same] = (dir, label ?? accounts[same].label, id, email, written);
            }

            return accounts.Select(a => (UsageSource)new ClaudeSource(a.dir)
            {
                Name = accounts.Count > 1 ? a.label ?? a.email ?? FolderLabel(a.dir) : null,
            }).ToList();
        }

        static IEnumerable<string> DistinctDirs(IEnumerable<string> dirs)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in dirs)
            {
                string dir = Files.ExpandHome(raw);
                if (dir != null && seen.Add(dir.TrimEnd('\\', '/')) && Directory.Exists(dir)) yield return dir.TrimEnd('\\', '/');
            }
        }

        static List<T3Instance> ReadT3Instances(string settingsPath)
        {
            var list = new List<T3Instance>();
            try
            {
                if (!File.Exists(settingsPath)) return list;
                if (!(Json.Get(Json.Parse(Files.ReadShared(settingsPath)), "providerInstances") is Dictionary<string, object> map)) return list;
                foreach (var entry in map)
                {
                    var instance = new T3Instance
                    {
                        Id = entry.Key,
                        Driver = Json.Str(Json.Get(entry.Value, "driver")),
                        DisplayName = Json.Str(Json.Get(entry.Value, "displayName")),
                        Enabled = Json.Bool(Json.Get(entry.Value, "enabled")) != false,
                        HomePath = Json.Str(Json.Get(entry.Value, "config", "homePath")),
                    };
                    if (string.IsNullOrWhiteSpace(instance.HomePath)) instance.HomePath = null;
                    foreach (object variable in Json.Arr(Json.Get(entry.Value, "environment")))
                    {
                        string name = Json.Str(Json.Get(variable, "name")), value = Json.Str(Json.Get(variable, "value"));
                        if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(value)) instance.Env[name] = value;
                    }
                    list.Add(instance);
                }
            }
            catch { /* T3 not installed or settings unreadable */ }
            return list;
        }

        static string FolderLabel(string dir)
        {
            string name = Path.GetFileName(dir);
            return string.IsNullOrEmpty(name) ? dir : name.TrimStart('.');
        }

        static string Sha256Hex(string text)
        {
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }
    }
}
