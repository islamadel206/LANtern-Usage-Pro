using System.IO;
using System.Text;

namespace Lantern.App.Services;

/// <summary>
/// Writes bounded local diagnostics for the packet-forwarding engine.
/// Logs never include packet payloads, credentials, or browsing contents.
/// </summary>
public static class EngineDiagnostics
{
    private static readonly object Sync = new();
    private const long MaximumLogBytes = 2 * 1024 * 1024;

    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LANternControl",
        "logs",
        "engine.log");

    public static void Write(string source, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Append(source, exception.ToString());
    }

    public static void WriteMessage(string source, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        Append(source, message);
    }

    private static void Append(string source, string details)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        try
        {
            var path = LogPath;
            var directory = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            lock (Sync)
            {
                Directory.CreateDirectory(directory);
                if (File.Exists(path) && new FileInfo(path).Length >= MaximumLogBytes)
                {
                    var previous = path + ".previous";
                    File.Delete(previous);
                    File.Move(path, previous);
                }

                var entry = new StringBuilder()
                    .AppendLine("============================================================")
                    .Append(DateTimeOffset.Now.ToString("O"))
                    .Append(" | ")
                    .AppendLine(source)
                    .AppendLine(details)
                    .ToString();
                File.AppendAllText(path, entry);
            }
        }
        catch
        {
            // Diagnostics must never interrupt packet forwarding or safe shutdown.
        }
    }
}
