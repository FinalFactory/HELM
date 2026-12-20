using System.Globalization;
using Helm.Platform.Linux.IO;

namespace Helm.Platform.Linux.Processes;

/// <summary>
/// Maps user ids to names from <c>{etc}/passwd</c>, cached and re-read only when a lookup misses and the file changed
/// (a user added since). Users that only exist in NSS sources (LDAP, sssd) are shown as their numeric id, as
/// <c>ps</c> does when it has no name: the id is the true owner, not an invented value. Not thread-safe.
/// </summary>
internal sealed class PasswdUserNames(string passwdPath)
{
    private Dictionary<uint, string> _names = [];
    private DateTime _loadedWriteTime = DateTime.MinValue;
    private bool _loaded;

    public string GetName(uint uid)
    {
        if (!_loaded)
        {
            Load();
        }

        if (_names.TryGetValue(uid, out var name))
        {
            return name;
        }

        if (WriteTime() != _loadedWriteTime)
        {
            Load();
            if (_names.TryGetValue(uid, out name))
            {
                return name;
            }
        }

        return uid.ToString(CultureInfo.InvariantCulture);
    }

    private void Load()
    {
        _loaded = true;
        _loadedWriteTime = WriteTime();
        var text = SysFile.ReadAllTextOrNull(passwdPath);
        _names = text is null ? [] : ProcPidParser.ParsePasswd(text);
    }

    private DateTime WriteTime()
    {
        try
        {
            return File.GetLastWriteTimeUtc(passwdPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }
}
