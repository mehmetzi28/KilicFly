namespace KilicFly.Core;

/// <summary>
/// Keeps the messages the app shows in a text file, so that a problem can still be looked up after KilicFly is closed.
/// At <paramref name="maxBytes"/> the file becomes the ".old" one and a new file starts, so it never grows without end.
/// </summary>
public sealed class MessageLog(string path, long maxBytes = 1_000_000)
{
    public string OldPath { get; } = Path.ChangeExtension(path, ".old.log");

    /// <summary>A message that can't be written is dropped: this must never disturb the app.</summary>
    public void Add(DateTime local, string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (new FileInfo(path) is { Exists: true } f && f.Length >= maxBytes) File.Move(path, OldPath, overwrite: true);
            File.AppendAllText(path, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{local:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
