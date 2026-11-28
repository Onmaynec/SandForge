namespace SandForge.Core;

/// <summary>Fail closed for reparse points and paths outside managed roots.</summary>
public static class SafePaths
{
    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool IsInside(string root, string path)
    {
        string prefix = Path.GetFullPath(root);
        if (!Path.EndsInDirectorySeparator(prefix)) prefix += Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(prefix, Comparison)
            && !Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), Comparison);
    }

    public static void RequireInside(string root, string candidate)
    {
        if (!IsInside(root, candidate)) throw new InvalidDataException("Путь находится за пределами разрешённого каталога.");
        RejectReparsePoints(candidate);
    }

    public static void RequireSessionWorkspace(string dataDirectory, string sessionId, string path)
    {
        string root = Path.Combine(dataDirectory, "sessions");
        RequireInside(root, path);
        if (!Path.GetFullPath(path).Equals(Path.GetFullPath(Path.Combine(root, sessionId)), Comparison))
            throw new InvalidDataException("Рабочий каталог не соответствует идентификатору сессии.");
    }

    public static void RejectReparsePoints(string path)
    {
        string? current = Path.GetFullPath(path);
        while (current is not null)
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Символические ссылки и точки повторной обработки запрещены.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            current = Path.GetDirectoryName(current);
        }
    }

    public static IEnumerable<string> EnumerateFiles(string root)
    {
        RejectReparsePoints(root);
        if (!Directory.Exists(root)) yield break;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string directory = pending.Pop();
            RejectReparsePoints(directory);
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                RequireInside(root, entry);
                if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0) pending.Push(entry);
                else yield return entry;
            }
        }
    }

    public static long Measure(string root, long limit, CancellationToken token)
    {
        long size = 0;
        foreach (string file in EnumerateFiles(root))
        {
            token.ThrowIfCancellationRequested();
            long bytes = new FileInfo(file).Length;
            if (bytes > limit - size) throw new InvalidDataException("Превышена общая квота рабочего каталога.");
            size += bytes;
        }
        return size;
    }
}

public static class SessionLease
{
    public static FileStream? TryAcquire(string dataDirectory, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new InvalidDataException("Некорректный идентификатор сессии.");
        string directory = Path.Combine(dataDirectory, "session-locks");
        SafePaths.RejectReparsePoints(directory);
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, sessionId + ".lock");
        SafePaths.RequireInside(directory, file);
        try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
}
