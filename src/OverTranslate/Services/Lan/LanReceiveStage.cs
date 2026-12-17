using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OverTranslate.Services.Lan;

// 断线期间目录仍可被本机其他程序访问。仅凭路径不能证明文件仍属于本批。
internal sealed class LanReceiveStage(string path)
{
    private readonly record struct Identity(uint Volume, uint High, uint Low, bool Directory);
    private readonly Dictionary<string, Identity> _owned = new(StringComparer.OrdinalIgnoreCase);
    public string Root { get; } = path;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);

    private static Identity Identify(SafeFileHandle handle)
    {
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
            throw new IOException("无法验证暂存项目。");
        var directory = info.Attributes.HasFlag(FileAttributes.Directory);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || !directory && info.Links != 1)
            throw new InvalidDataException("暂存项目不能是链接。");
        return new(info.Volume, info.IndexHigh, info.IndexLow, directory);
    }

    private static Identity Identify(string name)
    {
        // BACKUP_SEMANTICS 允许查询目录，OPEN_REPARSE_POINT 防止跟随链接。
        using var handle = CreateFileW(@"\\?\" + Path.GetFullPath(name), 0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0x02000000 | 0x00200000, IntPtr.Zero);
        return Identify(handle);
    }

    public void Verify(string name)
    {
        if (!_owned.TryGetValue(name, out var expected) || expected != Identify(name))
            throw new InvalidDataException("暂存项目已被替换或不属于本批。");
    }

    public void EnsureDirectory(string name)
    {
        if (_owned.ContainsKey(name)) { Verify(name); return; }
        if (Path.Exists(name)) throw new InvalidDataException("暂存目录冲突。");
        Directory.CreateDirectory(name);
        _owned.Add(name, Identify(name));
    }

    public FileStream Open(string name)
    {
        var resume = _owned.TryGetValue(name, out var expected);
        if (resume) Verify(name);
        var stream = new FileStream(name, resume ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 65536, true);
        try
        {
            var actual = Identify(stream.SafeFileHandle);
            if (resume && actual != expected) throw new InvalidDataException("暂存文件已被替换。");
            _owned[name] = actual;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    public void Discard()
    {
        // 不递归删除目录。遇到替换过的父目录就跳过整个分支，保留外来文件。
        if (_owned.Count == 0) return;
        var pending = new Stack<string>();
        var dirs = new Stack<string>();
        pending.Push(Root);
        while (pending.TryPop(out var name))
        {
            try
            {
                Verify(name);
                if (!_owned[name].Directory) { File.Delete(name); continue; }
                dirs.Push(name);
                foreach (var child in Directory.EnumerateFileSystemEntries(name))
                    if (_owned.ContainsKey(child)) pending.Push(child);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        foreach (var dir in dirs)
        {
            try { Verify(dir); Directory.Delete(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
    }
}
