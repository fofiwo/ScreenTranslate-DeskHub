using System.IO;
using DataFormats = System.Windows.DataFormats;
using IDataObject = System.Windows.IDataObject;

namespace OverTranslate.Services.Lan;

[Flags]
internal enum LanClipboardFileTypes
{
    None = 0, Images = 1, Text = 2, Documents = 4, Archives = 8, Audio = 16, Video = 32, Folders = 64
}

internal sealed record LanClipboardFileReception(LanClipboardFileTypes Types, Func<bool> CanApply,
    Func<string[], string, CancellationToken, Task> ApplyAsync);

internal static class LanClipboardFiles
{
    internal const int MaxCount = 100;
    internal const long MaxBytes = 256L * 1024 * 1024;

    internal static bool Allows(LanClipboardFileTypes types, string path) =>
        (types & (Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".tif" or ".tiff" or ".heic" or ".avif" => LanClipboardFileTypes.Images,
            ".txt" or ".md" or ".csv" or ".log" => LanClipboardFileTypes.Text,
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".odt" or ".ods" or ".odp" => LanClipboardFileTypes.Documents,
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" => LanClipboardFileTypes.Archives,
            ".mp3" or ".wav" or ".flac" or ".m4a" or ".ogg" or ".aac" => LanClipboardFileTypes.Audio,
            ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" or ".wmv" => LanClipboardFileTypes.Video,
            _ => LanClipboardFileTypes.None
        })) != 0;

    internal static string[] ReadPaths(IDataObject data, LanClipboardFileTypes types)
    {
        if (types == LanClipboardFileTypes.None) return [];
        var effect = data.GetDataPresent("Preferred DropEffect", false) ? data.GetData("Preferred DropEffect", false) : null;
        var flags = effect switch
        {
            MemoryStream stream when stream.Length == 4 => stream.ToArray()[0],
            byte[] { Length: >= 4 } bytes => bytes[0],
            _ => 0
        };
        if ((flags & 3) == 2) return []; // 资源管理器剪切只能在源电脑完成移动。
        if (data.GetData(DataFormats.FileDrop, false) is not string[] paths)
            throw new System.Runtime.InteropServices.ExternalException("文件剪贴板尚未就绪。");
        return paths.Where(path => !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path)
            && !path.StartsWith(@"\\", StringComparison.Ordinal) && (types.HasFlag(LanClipboardFileTypes.Folders) || Allows(types, path)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
