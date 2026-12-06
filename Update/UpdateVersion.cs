using System.Reflection;

namespace JeekTools.Update;

/// <summary>
/// Single-integer versioning convention: build number (= Git commit count) lives in AssemblyVersion.Major.
/// Local development builds use 0.
/// </summary>
public static class UpdateVersion
{
    public static int ReadMajor(Assembly? assembly)
    {
        var major = assembly?.GetName().Version?.Major ?? 0;
        return major > 0 ? major : 0;
    }

    public static int ReadEntryAssemblyMajor() => ReadMajor(Assembly.GetEntryAssembly());

    public static bool IsDevVersion(int version) => version <= 0;
}
