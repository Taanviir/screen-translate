using System.IO;

namespace ScreenTranslate;

/// <summary>Keeps errors after their message has gone from the screen. Never pass it text read from the screen.</summary>
static class ErrorLog
{
    public static readonly string FilePath = Path.Combine(Settings.Folder, "errors.log");
    const long LargestSize = 1 << 20;

    public static void Write(string where, Exception error)
    {
        try
        {
            Directory.CreateDirectory(Settings.Folder);
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length > LargestSize) File.Delete(FilePath);
            File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {where}: {error}{Environment.NewLine}");
        }
        catch (IOException) { }
    }
}
