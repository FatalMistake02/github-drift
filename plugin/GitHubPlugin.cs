using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Drift.Core.Interfaces;
using Drift.Core.Models;

namespace GitHubDrift;

public sealed class GitHubPlugin : INotificationPlugin, IDisposable
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(60);
    private const int SuccessfulPollsRequiredForRecovery = 3;
    private static readonly IReadOnlyList<RuleSelectOption> ReasonOptions =
    [
        new("approval_requested", "Deployment approval requested"),
        new("assign", "Assigned"),
        new("author", "Author"),
        new("ci_activity", "GitHub Actions completed"),
        new("comment", "Comment"),
        new("invitation", "Repository invitation"),
        new("manual", "Manually subscribed"),
        new("member_feature_requested", "Organization feature request"),
        new("mention", "Mention"),
        new("review_requested", "Review requested"),
        new("security_advisory_credit", "Security advisory credit"),
        new("security_alert", "Security alert"),
        new("state_change", "State changed"),
        new("subscribed", "Watching repository"),
        new("team_mention", "Team mention")
    ];
    private static readonly IReadOnlyList<RuleSelectOption> NotificationTypeOptions =
    [
        new("Commit", "Commit"),
        new("Discussion", "Discussion"),
        new("Issue", "Issue"),
        new("PullRequest", "Pull request"),
        new("Release", "Release"),
        new("WorkflowFailure", "Workflow failure"),
        new("Workflow", "Other workflow notification"),
        new("SecurityAlert", "Security alert"),
        new("Other", "Other")
    ];

    private readonly object _sync = new();
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    private readonly HttpClient _httpClient = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly HashSet<string> _repositories = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _owners = new(StringComparer.OrdinalIgnoreCase);

    private IPluginHost? _host;
    private Timer? _pollTimer;
    private PluginSettings _settings = new();
    private PluginState _state = new();
    private string _settingsDirectory = string.Empty;
    private string _settingsPath = string.Empty;
    private string _tokenPath = string.Empty;
    private string _statePath = string.Empty;
    private string? _pluginIconPath;
    private string? _lastError;
    private int _successfulPollsSinceError;
    private DateTimeOffset _nextRepositoryCatalogRefresh = DateTimeOffset.MinValue;
    private int _polling;
    private bool _disposed;

    public string Name => "GitHub";

    public NotificationRuleAction DefaultRuleAction
    {
        get
        {
            lock (_sync)
            {
                return _settings.DefaultAction;
            }
        }
    }

    public void Initialize(IPluginHost host)
    {
        _host = host;
        _pluginIconPath = host.GetPluginFilePath("assets/icon.svg");
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _settingsDirectory = Path.Combine(localAppData, "Drift", "PluginSettings", "GitHub");
        _settingsPath = Path.Combine(_settingsDirectory, "settings.json");
        _tokenPath = Path.Combine(_settingsDirectory, "token.bin");
        _statePath = Path.Combine(_settingsDirectory, "state.json");
        Directory.CreateDirectory(_settingsDirectory);

        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Drift-GitHub-Plugin/1.0");
        _httpClient.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _httpClient.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2026-03-10");

        LoadSettings();
        LoadState();
        _pollTimer = new Timer(PollTimerCallback, null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
    }

    public string? GetSettingsHtml()
    {
        var html = LoadPluginFile("settings.html");
        if (string.IsNullOrWhiteSpace(html))
        {
            return "<p>GitHub plugin settings could not be loaded.</p>";
        }

        PluginSettings settings;
        string? error;
        lock (_sync)
        {
            settings = _settings.Copy();
            error = _lastError;
        }

        var hasToken = File.Exists(_tokenPath);
        var tokenStatus = hasToken
            ? "A GitHub token is saved."
            : "No GitHub token is connected yet.";
        if (!string.IsNullOrWhiteSpace(error))
        {
            tokenStatus += $" Last error: {WebUtility.HtmlEncode(error)}";
        }

        return html
            .Replace("{tokenStatus}", tokenStatus)
            .Replace("{enabledChecked}", Checked(settings.Enabled))
            .Replace("{markReadOnClickChecked}", Checked(settings.MarkReadOnClick))
            .Replace("{notifyExistingChecked}", Checked(settings.NotifyExisting))
            .Replace("{sendSelected}", Selected(settings.DefaultAction == NotificationRuleAction.Send))
            .Replace("{blockSelected}", Selected(settings.DefaultAction == NotificationRuleAction.Block))
            .Replace("{pullRequestPriorityOptions}", PriorityOptions(settings.PullRequestPriority))
            .Replace("{issuePriorityOptions}", PriorityOptions(settings.IssuePriority))
            .Replace("{commitPriorityOptions}", PriorityOptions(settings.CommitPriority))
            .Replace("{discussionPriorityOptions}", PriorityOptions(settings.DiscussionPriority))
            .Replace("{releasePriorityOptions}", PriorityOptions(settings.ReleasePriority))
            .Replace("{workflowFailurePriorityOptions}", PriorityOptions(settings.WorkflowFailurePriority))
            .Replace("{workflowPriorityOptions}", PriorityOptions(settings.WorkflowPriority))
            .Replace("{securityPriorityOptions}", PriorityOptions(settings.SecurityPriority))
            .Replace("{mentionPriorityOptions}", PriorityOptions(settings.MentionPriority))
            .Replace("{defaultPriorityOptions}", PriorityOptions(settings.DefaultPriority));
    }

    public void OnSettingsSaved(string settingsJson)
    {
        var form = JsonSerializer.Deserialize<SettingsForm>(settingsJson, _jsonOptions)
            ?? new SettingsForm();

        var tokenChanged = false;
        Directory.CreateDirectory(_settingsDirectory);
        if (form.ClearToken)
        {
            if (File.Exists(_tokenPath))
            {
                File.Delete(_tokenPath);
            }
            tokenChanged = true;
        }
        else if (!string.IsNullOrWhiteSpace(form.Token))
        {
            File.WriteAllBytes(_tokenPath, ProtectToken(form.Token.Trim()));
            tokenChanged = true;
        }

        lock (_sync)
        {
            _settings = new PluginSettings
            {
                Enabled = form.Enabled,
                MarkReadOnClick = form.MarkReadOnClick,
                NotifyExisting = form.NotifyExisting,
                DefaultAction = string.Equals(form.DefaultAction, "block", StringComparison.OrdinalIgnoreCase)
                    ? NotificationRuleAction.Block
                    : NotificationRuleAction.Send,
                PullRequestPriority = ParsePriority(form.PullRequestPriority, NotificationPriority.Normal),
                IssuePriority = ParsePriority(form.IssuePriority, NotificationPriority.Normal),
                CommitPriority = ParsePriority(form.CommitPriority, NotificationPriority.Normal),
                DiscussionPriority = ParsePriority(form.DiscussionPriority, NotificationPriority.Normal),
                ReleasePriority = ParsePriority(form.ReleasePriority, NotificationPriority.Normal),
                WorkflowFailurePriority = ParsePriority(form.WorkflowFailurePriority, NotificationPriority.High),
                WorkflowPriority = ParsePriority(form.WorkflowPriority, NotificationPriority.Normal),
                SecurityPriority = ParsePriority(form.SecurityPriority, NotificationPriority.Critical),
                MentionPriority = ParsePriority(form.MentionPriority, NotificationPriority.High),
                DefaultPriority = ParsePriority(form.DefaultPriority, NotificationPriority.Normal)
            };
            _lastError = null;
            _successfulPollsSinceError = 0;
            if (tokenChanged)
            {
                _state = new PluginState();
                _repositories.Clear();
                _owners.Clear();
                _nextRepositoryCatalogRefresh = DateTimeOffset.MinValue;
            }
            SaveSettingsLocked();
            if (tokenChanged)
            {
                SaveStateLocked();
            }
        }

        _pollTimer?.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    public PluginRuleOptions GetRuleOptions()
    {
        lock (_sync)
        {
            var attributes = new List<RuleAttributeOption>
            {
                new()
                {
                    Key = "reason",
                    DisplayName = "Reason",
                    Values = ReasonOptions
                },
                new()
                {
                    Key = "subjectType",
                    DisplayName = "Notification type",
                    Values = NotificationTypeOptions
                }
            };

            if (_owners.Count > 0)
            {
                attributes.Add(new RuleAttributeOption
                {
                    Key = "owner",
                    DisplayName = "Owner or organization",
                    Values = _owners
                        .Order(StringComparer.OrdinalIgnoreCase)
                        .Select(value => new RuleSelectOption(value, value))
                        .ToList()
                });
            }

            if (_repositories.Count > 0)
            {
                attributes.Add(new RuleAttributeOption
                {
                    Key = "repository",
                    DisplayName = "Repository",
                    Values = _repositories
                        .Order(StringComparer.OrdinalIgnoreCase)
                        .Select(value => new RuleSelectOption(value, value))
                        .ToList()
                });
            }

            return new PluginRuleOptions
            {
                NotificationTypes = NotificationTypeOptions,
                Attributes = attributes
            };
        }
    }

    public IReadOnlyList<PluginNotificationTheme> GetNotificationThemes()
    {
        return
        [
            CreateNativeTheme("acrylic", "Acrylic", isDefault: true),
            CreateNativeTheme("dark", "Dark"),
            CreateNativeTheme("light", "Light")
        ];
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _shutdown.Cancel();
        _pollTimer?.Dispose();
        _pollTimer = null;
        _httpClient.Dispose();
        _shutdown.Dispose();
    }

    private async void PollTimerCallback(object? state)
    {
        if (_disposed || Interlocked.Exchange(ref _polling, 1) != 0)
        {
            return;
        }

        var nextPoll = DefaultPollInterval;
        try
        {
            nextPoll = await PollAsync(_shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ReportError($"Polling failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
            if (!_disposed)
            {
                _pollTimer?.Change(nextPoll, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private async Task<TimeSpan> PollAsync(CancellationToken cancellationToken)
    {
        PluginSettings settings;
        string? lastModified;
        lock (_sync)
        {
            settings = _settings.Copy();
            lastModified = _state.LastModified;
        }

        if (!settings.Enabled)
        {
            return DefaultPollInterval;
        }

        var token = ReadToken();
        if (string.IsNullOrWhiteSpace(token))
        {
            return DefaultPollInterval;
        }

        await RefreshRepositoryCatalogAsync(token, cancellationToken).ConfigureAwait(false);

        var notifications = new List<GitHubThread>();
        var nextPoll = DefaultPollInterval;
        string? responseLastModified = null;

        for (var page = 1; page <= 10; page++)
        {
            using var request = CreateApiRequest(
                HttpMethod.Get,
                $"https://api.github.com/notifications?all=false&participating=false&per_page=50&page={page}",
                token);
            if (page == 1 && DateTimeOffset.TryParse(lastModified, out var modifiedSince))
            {
                request.Headers.IfModifiedSince = modifiedSince;
            }

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (page == 1)
            {
                nextPoll = ReadPollInterval(response);
                responseLastModified = response.Content.Headers.LastModified?.ToString("R");
                if (responseLastModified is null &&
                    response.Headers.TryGetValues("Last-Modified", out var modifiedValues))
                {
                    responseLastModified = modifiedValues.FirstOrDefault();
                }
            }

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                RecordSuccessfulPoll();
                return nextPoll;
            }

            if (!response.IsSuccessStatusCode)
            {
                var detail = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "GitHub rejected the token. Create a classic token with the notifications scope.",
                    HttpStatusCode.Forbidden => "GitHub denied the request. Check the token's notifications scope and organization authorization.",
                    _ => $"GitHub returned {(int)response.StatusCode} {response.ReasonPhrase}."
                };
                ReportError(detail);
                return nextPoll;
            }

            var pageItems = JsonSerializer.Deserialize<List<GitHubThread>>(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false),
                _jsonOptions) ?? [];
            notifications.AddRange(pageItems);
            if (pageItems.Count < 50)
            {
                break;
            }
        }

        ProcessNotifications(notifications, responseLastModified, settings);
        RecordSuccessfulPoll();
        return nextPoll;
    }

    private async Task RefreshRepositoryCatalogAsync(
        string token,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (DateTimeOffset.UtcNow < _nextRepositoryCatalogRefresh)
            {
                return;
            }

            // Retry temporary failures later without adding repository-list
            // requests to every notification poll.
            _nextRepositoryCatalogRefresh = DateTimeOffset.UtcNow.AddMinutes(10);
        }

        var repositoryNames = new List<string>();
        for (var page = 1; ; page++)
        {
            using var request = CreateApiRequest(
                HttpMethod.Get,
                $"https://api.github.com/user/repos?visibility=all&affiliation=owner,collaborator,organization_member&sort=full_name&direction=asc&per_page=100&page={page}",
                token);
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            var pageItems = JsonSerializer.Deserialize<List<GitHubRepository>>(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false),
                _jsonOptions) ?? [];
            repositoryNames.AddRange(pageItems
                .Select(repository => repository.FullName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!));
            if (pageItems.Count < 100)
            {
                break;
            }
        }

        lock (_sync)
        {
            foreach (var repositoryName in repositoryNames)
            {
                CacheRepository(repositoryName);
            }

            _nextRepositoryCatalogRefresh = DateTimeOffset.UtcNow.AddHours(6);
            SaveStateLocked();
        }
    }

    private void ProcessNotifications(
        IReadOnlyList<GitHubThread> notifications,
        string? lastModified,
        PluginSettings settings)
    {
        var pending = new List<GitHubThread>();
        lock (_sync)
        {
            var isInitialSync = !_state.Initialized;
            foreach (var thread in notifications)
            {
                if (string.IsNullOrWhiteSpace(thread.Id) || thread.Repository is null || thread.Subject is null)
                {
                    continue;
                }

                CacheRepository(thread.Repository.FullName);
                var version = thread.UpdatedAt?.ToString("O") ?? string.Empty;
                var changed = !_state.SeenThreads.TryGetValue(thread.Id, out var previousVersion) ||
                              !string.Equals(previousVersion, version, StringComparison.Ordinal);
                _state.SeenThreads[thread.Id] = version;
                if (changed && (!isInitialSync || settings.NotifyExisting))
                {
                    pending.Add(thread);
                }
            }

            _state.Initialized = true;
            if (!string.IsNullOrWhiteSpace(lastModified))
            {
                _state.LastModified = lastModified;
            }
            TrimSeenThreads();
            SaveStateLocked();
        }

        foreach (var thread in pending.OrderBy(item => item.UpdatedAt))
        {
            SendNotification(thread, settings);
        }
    }

    private void SendNotification(GitHubThread thread, PluginSettings settings)
    {
        var repository = thread.Repository!;
        var subject = thread.Subject!;
        var owner = GetOwner(repository.FullName);
        var reason = thread.Reason ?? "unknown";
        var type = GetNotificationType(reason, subject.Type, subject.Title);
        var targetUrl = GetWebUrl(thread);
        var threadId = thread.Id!;

        _host?.Send(new Notification
        {
            Title = subject.Title ?? "GitHub notification",
            Body = $"{repository.FullName} · {DisplayReason(reason)}",
            Source = Name,
            Type = type,
            IconUrl = repository.Owner?.AvatarUrl ?? _pluginIconPath,
            Timestamp = thread.UpdatedAt ?? DateTimeOffset.UtcNow,
            Priority = GetPriority(reason, type, settings),
            SubAttributes = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
            {
                [Name] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["owner"] = owner,
                    ["repository"] = repository.FullName ?? string.Empty,
                    ["reason"] = reason,
                    ["subjectType"] = type
                }
            },
            ClickAction = () =>
            {
                OpenUrl(targetUrl);
                if (settings.MarkReadOnClick)
                {
                    _ = MarkReadAsync(threadId);
                }
            }
        });
    }

    private async Task MarkReadAsync(string threadId)
    {
        try
        {
            var token = ReadToken();
            if (string.IsNullOrWhiteSpace(token))
            {
                return;
            }

            using var request = CreateApiRequest(
                HttpMethod.Patch,
                $"https://api.github.com/notifications/threads/{Uri.EscapeDataString(threadId)}",
                token);
            using var response = await _httpClient.SendAsync(request, _shutdown.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                ReportError($"Could not mark a GitHub notification read ({(int)response.StatusCode}).");
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ReportError($"Could not mark a GitHub notification read: {ex.Message}");
        }
    }

    private static HttpRequestMessage CreateApiRequest(HttpMethod method, string url, string token)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static TimeSpan ReadPollInterval(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-Poll-Interval", out var values) &&
            int.TryParse(values.FirstOrDefault(), out var seconds))
        {
            return TimeSpan.FromSeconds(Math.Clamp(seconds, 30, 3600));
        }

        return DefaultPollInterval;
    }

    private void ReportError(string message)
    {
        var shouldNotify = false;
        lock (_sync)
        {
            shouldNotify = _lastError is null;
            _lastError = message;
            _successfulPollsSinceError = 0;
        }

        if (!shouldNotify)
        {
            return;
        }

        _host?.Send(new Notification
        {
            Title = "GitHub connection problem",
            Body = message,
            Source = Name,
            Type = "ConnectionError",
            IconUrl = _pluginIconPath,
            Priority = NotificationPriority.High,
            DurationMilliseconds = 8000
        });
    }

    private void RecordSuccessfulPoll()
    {
        lock (_sync)
        {
            if (_lastError is null)
            {
                _successfulPollsSinceError = 0;
                return;
            }

            _successfulPollsSinceError++;
            if (_successfulPollsSinceError >= SuccessfulPollsRequiredForRecovery)
            {
                _lastError = null;
                _successfulPollsSinceError = 0;
            }
        }
    }

    private void CacheRepository(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return;
        }

        _repositories.Add(fullName);
        var owner = GetOwner(fullName);
        if (!string.IsNullOrWhiteSpace(owner))
        {
            _owners.Add(owner);
        }
    }

    private void TrimSeenThreads()
    {
        if (_state.SeenThreads.Count <= 1000)
        {
            return;
        }

        _state.SeenThreads = _state.SeenThreads
            .OrderByDescending(pair => pair.Value, StringComparer.Ordinal)
            .Take(1000)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    private void LoadSettings()
    {
        var settings = new PluginSettings();
        TryOverlaySettings(settings, LoadPluginFile("settings.json"));
        if (File.Exists(_settingsPath))
        {
            TryOverlaySettings(settings, File.ReadAllText(_settingsPath));
        }

        lock (_sync)
        {
            _settings = settings;
            SaveSettingsLocked();
        }
    }

    private void LoadState()
    {
        PluginState state = new();
        try
        {
            if (File.Exists(_statePath))
            {
                state = JsonSerializer.Deserialize<PluginState>(File.ReadAllText(_statePath), _jsonOptions)
                    ?? new PluginState();
            }
        }
        catch
        {
            state = new PluginState();
        }

        lock (_sync)
        {
            _state = state;
            foreach (var repository in state.Repositories)
            {
                CacheRepository(repository);
            }
        }
    }

    private void SaveSettingsLocked()
    {
        Directory.CreateDirectory(_settingsDirectory);
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings, _jsonOptions));
    }

    private void SaveStateLocked()
    {
        Directory.CreateDirectory(_settingsDirectory);
        _state.Repositories = _repositories.Order(StringComparer.OrdinalIgnoreCase).ToList();
        File.WriteAllText(_statePath, JsonSerializer.Serialize(_state, _jsonOptions));
    }

    private void TryOverlaySettings(PluginSettings destination, string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        try
        {
            var source = JsonSerializer.Deserialize<PluginSettings>(json, _jsonOptions);
            if (source is null)
            {
                return;
            }

            destination.Enabled = source.Enabled;
            destination.MarkReadOnClick = source.MarkReadOnClick;
            destination.NotifyExisting = source.NotifyExisting;
            destination.DefaultAction = source.DefaultAction;
            destination.PullRequestPriority = source.PullRequestPriority;
            destination.IssuePriority = source.IssuePriority;
            destination.CommitPriority = source.CommitPriority;
            destination.DiscussionPriority = source.DiscussionPriority;
            destination.ReleasePriority = source.ReleasePriority;
            destination.WorkflowFailurePriority = source.WorkflowFailurePriority;
            destination.WorkflowPriority = source.WorkflowPriority;
            destination.SecurityPriority = source.SecurityPriority;
            destination.MentionPriority = source.MentionPriority;
            destination.DefaultPriority = source.DefaultPriority;
        }
        catch
        {
            // Keep defaults when a settings file is malformed.
        }
    }

    private string? ReadToken()
    {
        try
        {
            return File.Exists(_tokenPath)
                ? UnprotectToken(File.ReadAllBytes(_tokenPath))
                : null;
        }
        catch
        {
            return null;
        }
    }

    private string? LoadPluginFile(string relativePath)
    {
        try
        {
            var packagePath = _host?.GetPluginFilePath(relativePath);
            return string.IsNullOrWhiteSpace(packagePath) ? null : File.ReadAllText(packagePath);
        }
        catch
        {
            return null;
        }
    }

    private static PluginNotificationTheme CreateNativeTheme(
        string id,
        string displayName,
        bool isDefault = false) => new()
        {
            Id = id,
            DisplayName = displayName,
            IsDefault = isDefault,
            Layout = CreateNotificationLayout()
        };

    private static NativeNotificationLayoutDefinition CreateNotificationLayout()
    {
        var image = NativeNotificationLayoutNode.Value(NativeNotificationField.Image);
        image.Width = 48;
        image.Height = 48;
        image.VerticalAlignment = NativeNotificationAlignment.Start;

        var title = NativeNotificationLayoutNode.Value(NativeNotificationField.Title);
        title.Expand = true;

        var dismiss = NativeNotificationLayoutNode.Value(NativeNotificationField.Dismiss);
        dismiss.MarginLeft = 4;
        dismiss.MarginTop = -4;
        dismiss.MarginRight = -4;

        var header = NativeNotificationLayoutNode.Row(title, dismiss);
        header.Spacing = 12;

        var body = NativeNotificationLayoutNode.Value(NativeNotificationField.Body);

        var source = NativeNotificationLayoutNode.Value(NativeNotificationField.Source);
        source.Expand = true;

        var time = NativeNotificationLayoutNode.Value(NativeNotificationField.RelativeTime);
        var footer = NativeNotificationLayoutNode.Row(source, time);
        footer.Spacing = 12;
        footer.MarginTop = 4;

        var text = NativeNotificationLayoutNode.Column(header, body, footer);
        text.Expand = true;
        text.Spacing = 8;
        text.VerticalAlignment = NativeNotificationAlignment.Start;

        var content = NativeNotificationLayoutNode.Row(image, text);
        content.Spacing = 14;
        content.VerticalAlignment = NativeNotificationAlignment.Start;

        return new NativeNotificationLayoutDefinition
        {
            PaddingLeft = 18,
            PaddingTop = 16,
            PaddingRight = 18,
            PaddingBottom = 16,
            Content = content
        };
    }

    private static string GetWebUrl(GitHubThread thread)
    {
        var fallback = thread.Repository?.HtmlUrl ?? "https://github.com/notifications";
        if (!Uri.TryCreate(thread.Subject?.Url, UriKind.Absolute, out var apiUri) ||
            !string.Equals(apiUri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase))
        {
            return fallback;
        }

        var parts = apiUri.AbsolutePath.Trim('/').Split('/');
        if (parts.Length < 5 || !string.Equals(parts[0], "repos", StringComparison.OrdinalIgnoreCase))
        {
            return fallback;
        }

        var owner = parts[1];
        var repository = parts[2];
        var kind = parts[3].ToLowerInvariant();
        var identifier = parts[4];
        var webKind = kind switch
        {
            "pulls" => "pull",
            "commits" => "commit",
            "issues" => "issues",
            "discussions" => "discussions",
            "releases" => "releases",
            _ => null
        };

        return webKind is null
            ? fallback
            : $"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repository)}/{webKind}/{Uri.EscapeDataString(identifier)}";
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Opening the browser must not destabilize Drift.
        }
    }

    private static string GetNotificationType(string reason, string? subjectType, string? title)
    {
        if (string.Equals(reason, "security_alert", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(subjectType, "RepositoryVulnerabilityAlert", StringComparison.OrdinalIgnoreCase))
        {
            return "SecurityAlert";
        }

        if (string.Equals(subjectType, "CheckSuite", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(reason, "ci_activity", StringComparison.OrdinalIgnoreCase))
        {
            return LooksLikeWorkflowFailure(title) ? "WorkflowFailure" : "Workflow";
        }

        return subjectType switch
        {
            "PullRequest" => "PullRequest",
            "Issue" => "Issue",
            "Commit" => "Commit",
            "Discussion" => "Discussion",
            "Release" => "Release",
            _ => "Other"
        };
    }

    private static bool LooksLikeWorkflowFailure(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        return title.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
               title.Contains("cancelled", StringComparison.OrdinalIgnoreCase) ||
               title.Contains("canceled", StringComparison.OrdinalIgnoreCase) ||
               title.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
               title.Contains("action required", StringComparison.OrdinalIgnoreCase);
    }

    private static NotificationPriority GetPriority(
        string reason,
        string notificationType,
        PluginSettings settings)
    {
        if (string.Equals(notificationType, "SecurityAlert", StringComparison.OrdinalIgnoreCase))
        {
            return settings.SecurityPriority;
        }

        if (reason is "review_requested" or "approval_requested" or "mention" or "team_mention")
        {
            return settings.MentionPriority;
        }

        return notificationType switch
        {
            "PullRequest" => settings.PullRequestPriority,
            "Issue" => settings.IssuePriority,
            "Commit" => settings.CommitPriority,
            "Discussion" => settings.DiscussionPriority,
            "Release" => settings.ReleasePriority,
            "WorkflowFailure" => settings.WorkflowFailurePriority,
            "Workflow" => settings.WorkflowPriority,
            _ => settings.DefaultPriority
        };
    }

    private static string DisplayReason(string reason) =>
        ReasonOptions.FirstOrDefault(option =>
            string.Equals(option.Value, reason, StringComparison.OrdinalIgnoreCase))?.DisplayName
        ?? reason.Replace('_', ' ');

    private static string GetOwner(string? repository)
    {
        if (string.IsNullOrWhiteSpace(repository))
        {
            return string.Empty;
        }

        var separator = repository.IndexOf('/');
        return separator > 0 ? repository[..separator] : repository;
    }

    private static string Checked(bool value) => value ? "checked" : string.Empty;

    private static string Selected(bool value) => value ? "selected" : string.Empty;

    private static string PriorityOptions(NotificationPriority selected) => string.Join(
        string.Empty,
        Enum.GetValues<NotificationPriority>().Select(priority =>
            $"<option value=\"{priority.ToString().ToLowerInvariant()}\" {(priority == selected ? "selected" : string.Empty)}>{priority}</option>"));

    private static NotificationPriority ParsePriority(string? value, NotificationPriority fallback) =>
        Enum.TryParse<NotificationPriority>(value, ignoreCase: true, out var priority)
            ? priority
            : fallback;

    private static byte[] ProtectToken(string token) => Protect(Encoding.UTF8.GetBytes(token), encrypt: true);

    private static string UnprotectToken(byte[] encrypted) => Encoding.UTF8.GetString(Protect(encrypted, encrypt: false));

    private static byte[] Protect(byte[] input, bool encrypt)
    {
        var inputBlob = new DataBlob();
        var outputBlob = new DataBlob();
        try
        {
            inputBlob.Size = input.Length;
            inputBlob.Data = Marshal.AllocHGlobal(input.Length);
            Marshal.Copy(input, 0, inputBlob.Data, input.Length);

            var succeeded = encrypt
                ? CryptProtectData(ref inputBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out outputBlob)
                : CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out outputBlob);
            if (!succeeded)
            {
                throw new InvalidOperationException("Windows could not protect the GitHub token.");
            }

            var output = new byte[outputBlob.Size];
            Marshal.Copy(outputBlob.Data, output, 0, output.Length);
            return output;
        }
        finally
        {
            if (inputBlob.Data != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputBlob.Data);
            }
            if (outputBlob.Data != IntPtr.Zero)
            {
                LocalFree(outputBlob.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob input,
        string? description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob input,
        IntPtr description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private sealed class PluginSettings
    {
        public bool Enabled { get; set; } = true;
        public bool MarkReadOnClick { get; set; } = true;
        public bool NotifyExisting { get; set; }
        public NotificationRuleAction DefaultAction { get; set; } = NotificationRuleAction.Send;
        public NotificationPriority PullRequestPriority { get; set; } = NotificationPriority.Normal;
        public NotificationPriority IssuePriority { get; set; } = NotificationPriority.Normal;
        public NotificationPriority CommitPriority { get; set; } = NotificationPriority.Normal;
        public NotificationPriority DiscussionPriority { get; set; } = NotificationPriority.Normal;
        public NotificationPriority ReleasePriority { get; set; } = NotificationPriority.Normal;
        public NotificationPriority WorkflowFailurePriority { get; set; } = NotificationPriority.High;
        public NotificationPriority WorkflowPriority { get; set; } = NotificationPriority.Normal;
        public NotificationPriority SecurityPriority { get; set; } = NotificationPriority.Critical;
        public NotificationPriority MentionPriority { get; set; } = NotificationPriority.High;
        public NotificationPriority DefaultPriority { get; set; } = NotificationPriority.Normal;

        public PluginSettings Copy() => new()
        {
            Enabled = Enabled,
            MarkReadOnClick = MarkReadOnClick,
            NotifyExisting = NotifyExisting,
            DefaultAction = DefaultAction,
            PullRequestPriority = PullRequestPriority,
            IssuePriority = IssuePriority,
            CommitPriority = CommitPriority,
            DiscussionPriority = DiscussionPriority,
            ReleasePriority = ReleasePriority,
            WorkflowFailurePriority = WorkflowFailurePriority,
            WorkflowPriority = WorkflowPriority,
            SecurityPriority = SecurityPriority,
            MentionPriority = MentionPriority,
            DefaultPriority = DefaultPriority
        };
    }

    private sealed class SettingsForm
    {
        public string? Token { get; set; }
        public bool Enabled { get; set; }
        public bool MarkReadOnClick { get; set; }
        public bool NotifyExisting { get; set; }
        public string? DefaultAction { get; set; }
        public string? PullRequestPriority { get; set; }
        public string? IssuePriority { get; set; }
        public string? CommitPriority { get; set; }
        public string? DiscussionPriority { get; set; }
        public string? ReleasePriority { get; set; }
        public string? WorkflowFailurePriority { get; set; }
        public string? WorkflowPriority { get; set; }
        public string? SecurityPriority { get; set; }
        public string? MentionPriority { get; set; }
        public string? DefaultPriority { get; set; }
        public bool ClearToken { get; set; }
    }

    private sealed class PluginState
    {
        public bool Initialized { get; set; }
        public string? LastModified { get; set; }
        public Dictionary<string, string> SeenThreads { get; set; } = new(StringComparer.Ordinal);
        public List<string> Repositories { get; set; } = [];
    }

    private sealed class GitHubThread
    {
        public string? Id { get; set; }
        public GitHubRepository? Repository { get; set; }
        public GitHubSubject? Subject { get; set; }
        public string? Reason { get; set; }

        [JsonPropertyName("updated_at")]
        public DateTimeOffset? UpdatedAt { get; set; }
    }

    private sealed class GitHubRepository
    {
        [JsonPropertyName("full_name")]
        public string? FullName { get; set; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; set; }

        public GitHubOwner? Owner { get; set; }
    }

    private sealed class GitHubOwner
    {
        [JsonPropertyName("avatar_url")]
        public string? AvatarUrl { get; set; }
    }

    private sealed class GitHubSubject
    {
        public string? Title { get; set; }
        public string? Url { get; set; }
        public string? Type { get; set; }
    }
}
