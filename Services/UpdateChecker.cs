using System.IO;
using System.Text.Json;

namespace JavaDeck.Services;

public sealed class UpdateInfo
{
    public int Feature { get; set; }
    public string InstalledVersion { get; set; } = "";
    public string LatestVersion { get; set; } = "";
    public string Variant { get; set; } = "standard";
    public LibericaRelease? Release { get; set; }
    public bool HasUpdate => !string.IsNullOrEmpty(LatestVersion) && LatestVersion != InstalledVersion;
}

/// <summary>
/// 更新检查（大版本内的小版本 / 小构建更新）。
/// 策略：
///   • 每个已装大版本发一次 version-modifier=latest 查询，拿该大版本的最新构建（含下载链接）
///   • 在结果里按 BuildKey 取最大者，与已装版本严格比较，只有更新才报
/// 为什么不能只看 latestInFeatureVersion：
///   BellSoft 对同一大版本的 psu / cspu 两条构建线都会置 true。
///   实例：已装 17.0.21.0.3+5 时该标志为 true，但官方已有更新的 17.0.21.1+5（晚 3 周发布）。
///   因此「标志为 true = 已最新」的短路会漏掉小版本更新。
/// </summary>
public sealed class UpdateChecker : IDisposable
{
    private readonly LibericaClient _api;
    private readonly JdkStore _store;
    private Timer? _timer;

    public UpdateChecker(LibericaClient api, JdkStore store)
    {
        _api = api;
        _store = store;
    }

    public void Start(TimeSpan interval, Action<List<UpdateInfo>> onResult, Action<string>? onError = null)
    {
        Stop();
        _timer = new Timer(async _ =>
        {
            try { onResult(await CheckAsync()); }
            catch (Exception ex) { App.LogFatal(ex); onError?.Invoke(ex.Message); }
        }, null, TimeSpan.FromSeconds(3), interval);
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    public async Task<List<UpdateInfo>> CheckAsync(CancellationToken ct = default)
    {
        var installed = _store.LoadAll();
        var results = new List<UpdateInfo>();

        foreach (var jdk in installed.GroupBy(j => j.FeatureVersion))
        {
            ct.ThrowIfCancellationRequested();
            var current = jdk.OrderByDescending(j => j.InstalledAt).First();

            var bundleType = current.Variant switch
            {
                "full" => "jdk-full",
                "lite" => "jdk-lite",
                _ => "jdk",
            };

            LibericaRelease? latest;
            try { latest = await _api.GetLatestAsync(current.FeatureVersion, bundleType, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { App.LogFatal(ex); continue; }

            if (latest == null) continue;

            // 严格比较：只有官方最新构建确实比已装的新才算更新，绝不把降级报成更新
            if (LibericaClient.BuildKey(latest.Version) <= LibericaClient.BuildKey(current.Version))
                continue;

            results.Add(new UpdateInfo
            {
                Feature = current.FeatureVersion,
                InstalledVersion = current.Version,
                LatestVersion = latest.Version,
                Variant = current.Variant,
                Release = latest,
            });
        }

        return results;
    }

    public void Dispose() => Stop();
}

public sealed class UpdateSettings
{
    public bool Enabled { get; set; } = true;
    public int IntervalHours { get; set; } = 24;
    public DateTime? LastCheck { get; set; }

    private static string PathFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JavaDeck", "update.json");

    public static UpdateSettings Load()
    {
        try
        {
            if (File.Exists(PathFile))
                return JsonSerializer.Deserialize<UpdateSettings>(File.ReadAllText(PathFile)) ?? new();
        }
        catch { }
        return new();
    }

    public bool Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(PathFile)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(PathFile, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch (Exception ex)
        {
            SaveError = ex.Message;
            return false;
        }
    }

    public static string? SaveError { get; private set; }
}
