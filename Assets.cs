using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace ScreenTranslate;

/// <summary>Models and the llama.cpp runtime: pinned, checksummed, downloaded once.</summary>
public static class Assets
{
    const string OcrBase = "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/";
    public const string Detector = "PP-OCRv6_det_small";

    sealed record Asset(string Target, string Url, string Sha256, long Size);

    static readonly Asset[] Ocr =
    [
        Onnx("PP-OCRv6/det/" + Detector, "090f04abcd9d9a7498bc4ebf677e4cb9bdce1fe4197ddb7e529f1ef44e1ff94f", 9929594),
        Onnx("PP-OCRv6/rec/PP-OCRv6_rec_small", "6f327246b50388f3c176ae304bd95767ea6dc0c9ae92153ef8cbe210b3c14884", 21234383),
        Onnx("PP-OCRv5/rec/arabic_PP-OCRv5_rec_mobile", "c1192e632d0baa9146ae5b756a0e635e3dc63c1733737ebfd1629e87144e9295", 8023828),
        Onnx("PP-OCRv5/rec/cyrillic_PP-OCRv5_rec_mobile", "90f761b4bfcce0c8c561c0cb5c887b0971d3ec01c32164bdf7374a35b0982711", 8074092),
        Onnx("PP-OCRv5/rec/devanagari_PP-OCRv5_rec_mobile", "d6f0a906580e3fa6b324a318718f1f31f268b6ea8ef985f91c2012a37f52c91e", 7940361),
        Onnx("PP-OCRv5/rec/el_PP-OCRv5_rec_mobile", "b4368bccd557123c702b7549fee6cd1e94b581337d1c9b65310f109131542b7f", 7832350),
        Onnx("PP-OCRv5/rec/eslav_PP-OCRv5_rec_mobile", "08705d6721849b1347d26187f15a5e362c431963a2a62bfff4feac578c489aab", 7911802),
        Onnx("PP-OCRv5/rec/korean_PP-OCRv5_rec_mobile", "cd6e2ea50f6943ca7271eb8c56a877a5a90720b7047fe9c41a2e541a25773c9b", 13488748),
        Onnx("PP-OCRv5/rec/ta_PP-OCRv5_rec_mobile", "a42448808b7dea87597336f12438935f40353f1949e8360acd9e06b4da21bfe1", 7909926),
        Onnx("PP-OCRv5/rec/te_PP-OCRv5_rec_mobile", "a3690451b50028a09a3316a1274f7c05728151ea3f8fd392696397a7fefcbd92", 7923102),
        Onnx("PP-OCRv5/rec/th_PP-OCRv5_rec_mobile", "de541dd83161c241ff426f7ecfd602a0ba77d686cf3ab9a6c255ea82fd08006e", 7915294),
    ];

    static readonly Asset[] Local =
    [
        new("llama-b12774", "https://github.com/ggml-org/llama.cpp/releases/download/b12774/llama-b12774-bin-win-vulkan-x64.zip",
            "d29a16265d26ef7598209caaf1a544cbfa6abe2858c24b0ce4ae6bff87a76f22", 39160850),
        new("llm/Hy-MT3-1.8B-Q4_K_M.gguf", "https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/main/Hy-MT3-1.8B-Q4_K_M.gguf",
            "bae6e591103654ff43ef0de7d1492f6e6df1f955505f6bb2cc52e86fc399a942", 1348432160),
    ];

    public static string LlamaServer => Full("llama-b12774/llama-server.exe");
    public static string LanguageModel => Full("llm/Hy-MT3-1.8B-Q4_K_M.gguf");
    public static string OcrModel(string name) => Full($"ocr/{name}.onnx");

    static Asset Onnx(string path, string sha, long size) => new($"ocr/{Path.GetFileName(path)}.onnx", $"{OcrBase}{path}.onnx", sha, size);
    static string Full(string relative) => Path.Combine(Settings.Folder, relative.Replace('/', Path.DirectorySeparatorChar));
    static bool Exists(Asset a) => File.Exists(Full(a.Target)) || Directory.Exists(Full(a.Target));

    static IEnumerable<Asset> Missing(Engine engine) =>
        (engine == Engine.Local ? Ocr.Concat(Local) : Ocr).Where(a => !Exists(a));

    public static long MissingBytes(Engine engine) => Missing(engine).Sum(a => a.Size);

    public static async Task DownloadAsync(Engine engine, IProgress<string> progress, CancellationToken ct)
    {
        var missing = Missing(engine).ToArray();
        long total = missing.Sum(a => a.Size), done = 0;
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        // ModelScope refuses requests that do not name their client.
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ScreenTranslate/1.0");
        foreach (var asset in missing)
        {
            var target = Full(asset.Target);
            var partial = target + ".part";
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = File.Create(partial))
            {
                var buffer = new byte[1 << 20];
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    progress.Report($"Downloading models: {done >> 20} of {total >> 20} MB");
                }
            }
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != asset.Sha256)
            {
                File.Delete(partial);
                throw new InvalidDataException($"The download of {Path.GetFileName(asset.Target)} was corrupted. Try again.");
            }
            if (asset.Url.EndsWith(".zip")) Unpack(partial, target);
            else File.Move(partial, target);
        }
    }

    static void Unpack(string zip, string target)
    {
        var staging = target + ".unpacking";
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        ZipFile.ExtractToDirectory(zip, staging);
        Directory.Move(staging, target);
        File.Delete(zip);
    }
}
