using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace ScreenTranslate;

public interface ITranslator : IDisposable
{
    int Parallelism { get; }

    /// <summary>Whether to send many unrelated texts in one request. A cloud service answers those sooner than many small requests.</summary>
    bool TakesWholePages => false;

    /// <summary>What went wrong with the chosen service while another one does the work, or null.</summary>
    string? Problem => null;

    Task PrepareAsync(CancellationToken ct);

    /// <param name="texts">One text, or several short labels such as menu items that make sense of each other.</param>
    Task<string[]> TranslateAsync(IReadOnlyList<string> texts, Language? from, Language to, CancellationToken ct);
}

public interface ICloudTranslator : ITranslator
{
    /// <summary>Translates one word, which fails for every reason a real text would.</summary>
    /// <returns>What to tell the user when the key works.</returns>
    Task<string> CheckKeyAsync(CancellationToken ct);
}

public static class Translator
{
    const int Attempts = 4;
    static readonly TimeSpan Slow = TimeSpan.FromSeconds(2.5);

    public static ITranslator Create(Settings settings) => settings.Engine == Engine.Local ? new LocalTranslator()
        : new FallbackTranslator(Cloud(settings), () => new LocalTranslator(), () => Assets.MissingBytes(Engine.Local) == 0);

    public static ICloudTranslator Cloud(Settings settings) => Cloud(settings.Engine, settings.Engine == Engine.DeepL ? settings.DeepLKey : settings.GoogleKey);

    public static ICloudTranslator Cloud(Engine engine, string key) => engine == Engine.DeepL ? new DeepLTranslator(key) : new GoogleTranslator(key);

    public static Task TryAsync(ITranslator service, CancellationToken ct) => service.TranslateAsync(["你好"], null, Languages.Find("en")!, ct);

    public static HttpClient CloudClient() =>
        new(new SocketsHttpHandler { PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>Opens the connection while the screen is still being read. A failure shows up again with the first text.</summary>
    public static async Task ConnectAsync(HttpClient http, string host)
    {
        try { using var _ = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, host)); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>Sends a request, and again after a pause when the service is too busy.</summary>
    public static async Task<JsonElement> SendAsync(HttpClient http, Func<HttpRequestMessage> request, string service, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            using var response = await SendAgainIfSlowAsync(http, request, ct);
            if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable) || attempt == Attempts)
                return await ReadAsync(response, service, ct);
            await Task.Delay(TimeSpan.FromMilliseconds(400 << attempt), ct);
        }
    }

    /// <summary>Names the source of mixed text. Left to guess, a service takes it for the target language and returns it as it was.</summary>
    public static async Task<string[]> NamingSourcesAsync(IReadOnlyList<string> texts, Language? from, Language to, Func<string[], Language?, Task<string[]>> translate)
    {
        var translated = new string[texts.Count];
        await Task.WhenAll(Enumerable.Range(0, texts.Count).GroupBy(i => from ?? MixedText.SourceIn(texts[i], to)).Select(async group =>
        {
            var places = group.ToArray();
            foreach (var (place, text) in places.Zip(await translate([.. places.Select(i => texts[i])], group.Key))) translated[place] = text;
        }));
        return translated;
    }

    /// <summary>A request now and then gets no answer for many seconds. A second one then usually does at once.</summary>
    static async Task<HttpResponseMessage> SendAgainIfSlowAsync(HttpClient http, Func<HttpRequestMessage> request, CancellationToken ct)
    {
        var first = http.SendAsync(request(), ct);
        if (await Task.WhenAny(first, Task.Delay(Slow, ct)) == first) return await first;
        var second = http.SendAsync(request(), ct);
        var sooner = await Task.WhenAny(first, second);
        var other = sooner == first ? second : first;
        if (!sooner.IsCompletedSuccessfully) return await other;
        _ = other.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); else _ = t.Exception; }, TaskScheduler.Default);
        return await sooner;
    }

    static async Task<JsonElement> ReadAsync(HttpResponseMessage response, string service, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            var details = await response.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException((int)response.StatusCode switch
            {
                403 when details.Contains("SERVICE_DISABLED") => "Turn on the Cloud Translation API in Google Cloud.",
                403 when details.Contains("BILLING_DISABLED") => "Turn on billing in Google Cloud.",
                403 when details.Contains("API_KEY_SERVICE_BLOCKED") => "This key isn't allowed to use the Cloud Translation API.",
                400 or 401 or 403 => $"{service} does not accept the API key.",
                429 => $"{service} is too busy.",
                456 => $"The {service} characters are used up.",
                var code => $"{service} returned error {code}.",
            });
        }
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }
}

/// <summary>Hy-MT3 on a private llama.cpp server. Uses the GPU through Vulkan when there is one.</summary>
public sealed class LocalTranslator : ITranslator
{
    static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(90);
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    readonly CancellationTokenSource _disposed = new();
    readonly Lock _starting = new();
    Process? _server;
    Task? _loading;

    /// <summary>Eight at once was the fastest on an Intel Arc 140T: 4 took 20% longer and 12 took 80% longer.</summary>
    public int Parallelism => 8;

    /// <summary>Loading belongs to the translator, not the caller, so a session that stops early cannot leave it half done for the next.</summary>
    public Task PrepareAsync(CancellationToken ct)
    {
        lock (_starting)
        {
            bool usable = _loading is { IsCompleted: false } || _loading is { IsCompletedSuccessfully: true } && _server is { HasExited: false };
            if (!usable) _loading = Task.Run(() => StartAsync(_disposed.Token));
            return _loading!.WaitAsync(ct);
        }
    }

    async Task StartAsync(CancellationToken ct)
    {
        StopServer();
        var port = FreePort();
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var start = new ProcessStartInfo(Assets.LlamaServer)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(Assets.LlamaServer),
            Environment =
            {
                ["LLAMA_API_KEY"] = key,
                // llama.cpp needs the Visual C++ runtime, which we ship beside our own exe.
                ["PATH"] = AppContext.BaseDirectory + ";" + Environment.GetEnvironmentVariable("PATH"),
            },
        };
        foreach (var arg in new[] { "-m", Assets.LanguageModel, "--host", "127.0.0.1", "--port", $"{port}", "--jinja",
                     "-ngl", "99", "-np", $"{Parallelism}", "-c", $"{Parallelism * 2048}", "-t", "2" })
            start.ArgumentList.Add(arg);
        _server = Process.Start(start)!;
        Native.KillWithUs(_server);

        var address = $"http://127.0.0.1:{port}/";
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < LoadTimeout)
        {
            if (_server.HasExited) throw new InvalidOperationException($"The local translator stopped with code {_server.ExitCode}.");
            try
            {
                using var health = await _http.GetAsync(address + "health", ct);
                if (health.IsSuccessStatusCode)
                {
                    Address = address;
                    // Compiles the GPU shaders and caches the instruction in every slot while the screen is still being read.
                    await Task.WhenAll(Enumerable.Range(0, Parallelism).Select(_ => TranslateAsync(["你好"], null, Languages.Find("en")!, ct)));
                    return;
                }
            }
            catch (HttpRequestException) { }
            await Task.Delay(100, ct);
        }
        throw new TimeoutException("The local translator took too long to load.");
    }

    string Address { get; set; } = "";

    /// <summary>The prompts are the ones Hy-MT3 was trained on. A menu word alone is ambiguous, so labels go together as one list.</summary>
    public async Task<string[]> TranslateAsync(IReadOnlyList<string> texts, Language? from, Language to, CancellationToken ct)
    {
        if (texts.Count == 1)
            return [await AskAsync($"Translate the following text into {to.Name}. Note that you should only output the translated result " +
                                   $"without any additional explanation:\n\n{texts[0]}", texts[0].Length, ct)];

        var list = await AskAsync(WithBackground("Each line is a separate menu item or button in an app.", string.Join("\n", texts), to), texts.Sum(t => t.Length + 10), ct);
        var lines = list.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == texts.Count) return lines;

        var single = new List<string>();
        foreach (var text in texts)
            single.Add(await AskAsync(WithBackground($"The text is a menu item or button in an app. Other items beside it: {string.Join(", ", texts.Where(t => t != text))}", text, to), text.Length, ct));
        return [.. single];
    }

    static string WithBackground(string background, string text, Language to) =>
        $"[Background Information]\n{background}\n\nPlease translate the following text into {to.Name}, taking the provided background " +
        $"information into consideration.\n\n[Source Text]\n{text}";

    async Task<string> AskAsync(string prompt, int length, CancellationToken ct)
    {
        var request = new
        {
            messages = new[] { new { role = "user", content = prompt } },
            temperature = 0,
            repeat_penalty = 1.05,
            max_tokens = Math.Min(1024, 64 + length * 3),
        };
        using var response = await _http.PostAsJsonAsync(Address + "v1/chat/completions", request, ct);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"The local translator failed: {body.GetProperty("error").GetProperty("message").GetString()}");
        return body.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()!.Trim();
    }

    static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    void StopServer()
    {
        if (_server is { HasExited: false }) _server.Kill();
        _server?.Dispose();
        _server = null;
    }

    public void Dispose()
    {
        _disposed.Cancel();
        StopServer();
        _http.Dispose();
    }
}

/// <summary>Uses a cloud service, and this PC whenever that fails.</summary>
public sealed class FallbackTranslator(ITranslator cloud, Func<ITranslator> createLocal, Func<bool> canRunLocally) : ITranslator
{
    static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);
    readonly Lock _creating = new();
    ITranslator? _local;
    DateTime _failedAt;

    public string? Problem { get; private set; }

    bool UseLocal => Problem != null && DateTime.UtcNow - _failedAt < RetryAfter;

    public int Parallelism => UseLocal ? Local.Parallelism : cloud.Parallelism;

    public bool TakesWholePages => !UseLocal && cloud.TakesWholePages;

    ITranslator Local
    {
        get { lock (_creating) return _local ??= createLocal(); }
    }

    public async Task PrepareAsync(CancellationToken ct)
    {
        if (UseLocal) await Local.PrepareAsync(ct);
        else
            try { await cloud.PrepareAsync(ct); }
            catch (Exception e) when (CanReplace(e, ct)) { await Local.PrepareAsync(ct); }
    }

    public async Task<string[]> TranslateAsync(IReadOnlyList<string> texts, Language? from, Language to, CancellationToken ct)
    {
        if (!UseLocal)
            try
            {
                var translated = await cloud.TranslateAsync(texts, from, to, ct);
                Problem = null;
                return translated;
            }
            catch (Exception e) when (CanReplace(e, ct)) { }

        await Local.PrepareAsync(ct);
        // These may have been put together for the cloud service. To the local model a list means menu items.
        using var free = new SemaphoreSlim(Local.Parallelism);
        return cloud.TakesWholePages ? await Task.WhenAll(texts.Select(OneAsync)) : await Local.TranslateAsync(texts, from, to, ct);

        async Task<string> OneAsync(string text)
        {
            await free.WaitAsync(ct);
            try { return (await Local.TranslateAsync([text], from, to, ct))[0]; }
            finally { free.Release(); }
        }
    }

    bool CanReplace(Exception e, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !canRunLocally()) return false;
        ErrorLog.Write("cloud translation", e);
        _failedAt = DateTime.UtcNow;
        Problem = e switch
        {
            HttpRequestException => "No connection to the translation service.",
            OperationCanceledException => "The translation service did not answer in time.",
            _ => e.Message,
        };
        return true;
    }

    public void Dispose()
    {
        cloud.Dispose();
        _local?.Dispose();
    }
}

public sealed class DeepLTranslator(string key) : ICloudTranslator
{
    readonly HttpClient _http = Translator.CloudClient();
    readonly string _host = key.EndsWith(":fx") ? "https://api-free.deepl.com" : "https://api.deepl.com";

    public int Parallelism => 2;

    public bool TakesWholePages => true;

    public Task PrepareAsync(CancellationToken ct)
    {
        if (key.Length == 0) throw new InvalidOperationException("Add a DeepL API key in Settings.");
        _ = Translator.ConnectAsync(_http, _host);
        return Task.CompletedTask;
    }

    public async Task<string> CheckKeyAsync(CancellationToken ct)
    {
        await Translator.TryAsync(this, ct);
        var usage = await SendAsync(HttpMethod.Get, "/v2/usage", null, ct);
        long limit = usage.GetProperty("character_limit").GetInt64(), left = Math.Max(0, limit - usage.GetProperty("character_count").GetInt64());
        return $"Connected. {left:N0} of {limit:N0} characters left.";
    }

    public Task<string[]> TranslateAsync(IReadOnlyList<string> texts, Language? from, Language to, CancellationToken ct) =>
        Translator.NamingSourcesAsync(texts, from, to, (some, source) => RequestAsync(some, source, to, ct));

    async Task<string[]> RequestAsync(string[] texts, Language? from, Language to, CancellationToken ct)
    {
        var body = new Dictionary<string, object> { ["text"] = texts, ["target_lang"] = to.DeepLTarget };
        if (from != null) body["source_lang"] = from.DeepLSource;
        var result = await SendAsync(HttpMethod.Post, "/v2/translate", body, ct);
        return result.GetProperty("translations").EnumerateArray().Select(t => t.GetProperty("text").GetString()!).ToArray();
    }

    Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct) => Translator.SendAsync(_http, () => new(method, _host + path)
    {
        Headers = { Authorization = new AuthenticationHeaderValue("DeepL-Auth-Key", key) },
        Content = body == null ? null : JsonContent.Create(body),
    }, "DeepL", ct);

    public void Dispose() => _http.Dispose();
}

public sealed class GoogleTranslator(string key) : ICloudTranslator
{
    const string Host = "https://translation.googleapis.com";
    readonly HttpClient _http = Translator.CloudClient();

    public int Parallelism => 2;

    public bool TakesWholePages => true;

    public Task PrepareAsync(CancellationToken ct)
    {
        if (key.Length == 0) throw new InvalidOperationException("Add a Google Cloud API key in Settings.");
        _ = Translator.ConnectAsync(_http, Host);
        return Task.CompletedTask;
    }

    public async Task<string> CheckKeyAsync(CancellationToken ct)
    {
        await Translator.TryAsync(this, ct);
        return "Connected.";
    }

    public Task<string[]> TranslateAsync(IReadOnlyList<string> texts, Language? from, Language to, CancellationToken ct) =>
        Translator.NamingSourcesAsync(texts, from, to, (some, source) => RequestAsync(some, source, to, ct));

    async Task<string[]> RequestAsync(string[] texts, Language? from, Language to, CancellationToken ct)
    {
        var body = new Dictionary<string, object> { ["q"] = texts, ["target"] = to.GoogleCode, ["format"] = "text" };
        if (from != null) body["source"] = from.GoogleCode;
        var result = await SendAsync(HttpMethod.Post, "", body, ct);
        return result.GetProperty("data").GetProperty("translations").EnumerateArray().Select(t => t.GetProperty("translatedText").GetString()!).ToArray();
    }

    Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct) => Translator.SendAsync(_http, () => new(method, Host + "/language/translate/v2" + path)
    {
        Headers = { { "X-goog-api-key", key } },
        Content = body == null ? null : JsonContent.Create(body),
    }, "Google", ct);

    public void Dispose() => _http.Dispose();
}
