namespace MemoryWorkbench.Core;

public static class WindowsExecutable
{
    public static string Find(string name, string path)
    {
        if (string.IsNullOrEmpty(name) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return "";
        foreach (var entry in path.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim('"');
            if (!Path.IsPathFullyQualified(directory))
                continue;
            var file = Path.Combine(directory, name + ".exe");
            if (File.Exists(file))
                return file;
        }
        return "";
    }
}
