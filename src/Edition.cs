namespace Lumi;

/// <summary>
/// Free and Supporter editions come from the same open source code.
/// Supporter builds are made with: dotnet publish -p:Edition=Supporter
/// </summary>
internal static class Edition
{
#if SUPPORTER
    public static readonly bool IsSupporter = true;
#else
    public static readonly bool IsSupporter = false;
#endif

    public const string Version = "1.0.0";

    /// <summary>Where people get Lumi Supporter (4 € lifetime). Replace with the real Ko-fi page.</summary>
    public const string SupportUrl = "https://ko-fi.com/smerk";

    public const string RepoUrl = "https://github.com/mcernu/lumi";
}
