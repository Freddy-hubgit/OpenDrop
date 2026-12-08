internal static class ReceiveFolderPreference
{
    public static string? Read(string path)
    {
        try
        {
            var folder = File.ReadAllText(path);
            return Path.IsPathFullyQualified(folder) ? Path.GetFullPath(folder) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public static void Save(string path, string folder)
    {
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + $".{Guid.NewGuid():N}.part";
        try
        {
            File.WriteAllText(temporary, Path.GetFullPath(folder));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
