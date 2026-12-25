namespace ServiceLib.Security;

/// <summary>
/// Confines custom configuration reads strictly to non-reparse files inside guiConfigs.
/// </summary>
public static class SafeConfigPathPolicy
{
    public static IReadOnlyList<string> PreferenceFiles { get; } =
        Array.AsReadOnly(new[] { "xvpn-meta.json", "xvpn-settings.json", "xvpn-tests.json" });

    private static readonly HashSet<string> _reservedFileNames = new(PreferenceFiles, StringComparer.OrdinalIgnoreCase)
    {
        "guiNConfig.json",
        "guiNDB.db",
        "guiNDB.db-wal",
        "guiNDB.db-shm",
        "Mixin.yaml",
    };

    public static bool TryResolveGuiConfigFile(string? rawAddress, bool allowYaml, out string safeFullPath)
    {
        safeFullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawAddress))
        {
            return false;
        }

        var trimmed = rawAddress.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var configsRootRaw = Utils.GetConfigPath();
            if (string.IsNullOrWhiteSpace(configsRootRaw))
            {
                return false;
            }

            var configsRoot = Path.GetFullPath(configsRootRaw)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(configsRoot))
            {
                return false;
            }

            var candidate = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Combine(configsRoot, trimmed));

            var configsPrefix = configsRoot + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(configsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var ext = Path.GetExtension(candidate);
            var extAllowed = string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase)
                || (allowYaml && (string.Equals(ext, ".yaml", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ext, ".yml", StringComparison.OrdinalIgnoreCase)));
            if (!extAllowed)
            {
                return false;
            }

            var baseName = Path.GetFileName(candidate);
            if (string.IsNullOrEmpty(baseName) || _reservedFileNames.Contains(baseName))
            {
                return false;
            }

            var fileInfo = new FileInfo(candidate);
            if (!fileInfo.Exists)
            {
                return false;
            }

            if (IsReparseOrSymlink(fileInfo))
            {
                return false;
            }

            if (fileInfo.ResolveLinkTarget(returnFinalTarget: true) != null)
            {
                return false;
            }

            var dir = fileInfo.Directory;
            while (dir != null)
            {
                var dirFull = Path.GetFullPath(dir.FullName)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                if (IsReparseOrSymlink(dir) || dir.ResolveLinkTarget(returnFinalTarget: true) != null)
                {
                    return false;
                }

                if (string.Equals(dirFull, configsRoot, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if (!dirFull.StartsWith(configsPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                dir = dir.Parent;
            }

            safeFullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryDeleteGuiConfigFile(string? rawAddress)
    {
        if (!TryResolveGuiConfigFile(rawAddress, allowYaml: true, out var safeFullPath))
        {
            return false;
        }

        try
        {
            File.Delete(safeFullPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryDeleteTempFile(string? rawTempPath)
    {
        if (string.IsNullOrWhiteSpace(rawTempPath))
        {
            return false;
        }

        var trimmed = rawTempPath.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var tempRootRaw = Utils.GetTempPath();
            if (string.IsNullOrWhiteSpace(tempRootRaw))
            {
                return false;
            }

            var tempRoot = Path.GetFullPath(tempRootRaw)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(tempRoot))
            {
                return false;
            }

            var candidate = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Combine(tempRoot, trimmed));
            var tempPrefix = tempRoot + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(tempPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var fileInfo = new FileInfo(candidate);
            if (!fileInfo.Exists || IsReparseOrSymlink(fileInfo) || fileInfo.ResolveLinkTarget(returnFinalTarget: true) != null)
            {
                return false;
            }

            var dir = fileInfo.Directory;
            while (dir != null)
            {
                var dirFull = Path.GetFullPath(dir.FullName)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (IsReparseOrSymlink(dir) || dir.ResolveLinkTarget(returnFinalTarget: true) != null)
                {
                    return false;
                }
                if (string.Equals(dirFull, tempRoot, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                if (!dirFull.StartsWith(tempPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                dir = dir.Parent;
            }

            File.Delete(candidate);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsReparseOrSymlink(FileSystemInfo info)
    {
        return (info.Attributes & FileAttributes.ReparsePoint) != 0
            || info.LinkTarget != null;
    }
}
