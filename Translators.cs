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
    Task PrepareAsync(CancellationToken ct);

    /// <param name="texts">One text, or several short labels such as menu items that make sense of each other.</param>
    Task<string[]> TranslateAsync(IReadOnlyList<string> texts, Language? from, Language to, CancellationToken ct);
}

public static class Translator
{
    public static ITranslator Create(Settings settings) => settings.Engine switch
    {
        Engine.DeepL => new DeepLTranslator(settings.DeepLKey),
        Engine.Google => new GoogleTranslator(settings.GoogleKey),
        _ => new LocalTranslator(),
    };

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response, string service, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException((int)response.StatusCode switch
            {
                400 or 401 or 403 => $"{service} rejected the request. Check the API key in Settings.",
                429 => $"{service} is rate limiting. Wait a moment.",
                456 => $"The {service} quota is used up for this month.",
                var code => $"{service} returned error {code}.",
            });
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

public sealed class DeepLTranslator(string key) : ITranslator
{
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    readonly string _host = key.EndsWith(":fx") ? "https://api-free.deepl.com" : "https://api.deepl.com";

    public int Parallelism => 6;

    public Task PrepareAsync(CancellationToken ct) =>
        key.Length > 0 ? Task.CompletedTask : throw new InvalidOperationException("Add a DeepL API key in Settings.");

    public async Task<string[]> TranslateAsync(IReadOnlyList<string> texts, Language? from, Language to, CancellationToken ct)
    {
        var body = new Dictionary<string, object> { ["text"] = texts, ["target_lang"] = to.DeepLTarget };
        if (from != null) body["source_lang"] = from.DeepLSource;
        using var request = new HttpRequestMessage(HttpMethod.Post, _host + "/v2/translate") { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("DeepL-Auth-Key", key);
        using var response = await _http.SendAsync(request, ct);
        var result = await Translator.ReadAsync(response, "DeepL", ct);
        return result.GetProperty("translations").EnumerateArray().Select(t => t.GetProperty("text").GetString()!).ToArray();
    }

    public void Dispose() => _http.Dispose();
}

public sealed class GoogleTranslator(string key) : ITranslator
{
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public int Parallelism => 6;

    public Task PrepareAsync(CancellationToken ct) =>
        key.Length > 0 ? Task.CompletedTask : throw new InvalidOperationException("Add a Google Cloud API key in Settings.");

    public async Task<string[]> TranslateAsync(IReadOnlyList<string> texts, Language? from, Language to, CancellationToken ct)
    {
        var body = new Dictionary<string, object> { ["q"] = texts, ["target"] = to.GoogleCode, ["format"] = "text" };
        if (from != null) body["source"] = from.GoogleCode;
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://translation.googleapis.com/language/translate/v2") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-goog-api-key", key);
        using var response = await _http.SendAsync(request, ct);
        var result = await Translator.ReadAsync(response, "Google", ct);
        return result.GetProperty("data").GetProperty("translations").EnumerateArray().Select(t => t.GetProperty("translatedText").GetString()!).ToArray();
    }

    public void Dispose() => _http.Dispose();
}
