using System;
using System.IO;
using System.Text;

namespace Stremio.Storage;

public static class AtomicTextFileStore
{
    public static string? Read(string directoryPath, string fileName)
    {
        string path = ResolvePath(directoryPath, fileName);
        return File.Exists(path)
            ? File.ReadAllText(path, Encoding.UTF8)
            : null;
    }

    public static void Write(
        string directoryPath,
        string fileName,
        string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        string path = ResolvePath(directoryPath, fileName);
        Directory.CreateDirectory(directoryPath);
        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(
                temporaryPath,
                content,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            catch
            {
            }
        }
    }

    private static string ResolvePath(string directoryPath, string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (!string.Equals(
                Path.GetFileName(fileName),
                fileName,
                StringComparison.Ordinal) ||
            fileName is "." or "..")
        {
            throw new ArgumentException(
                "The local-state file name must be a single leaf name.",
                nameof(fileName));
        }

        string directory = Path.GetFullPath(directoryPath).TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        string path = Path.GetFullPath(Path.Combine(directory, fileName));
        string expectedPrefix = directory + Path.DirectorySeparatorChar;
        if (!path.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "The local-state file must remain inside its directory.",
                nameof(fileName));
        }
        return path;
    }
}
