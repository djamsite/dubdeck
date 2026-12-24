using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DubDeck.App;

/// <summary>What is different when DubDeck was installed from the Microsoft Store.</summary>
internal static class Store
{
    /// <summary>The name of the package, or null for the normal installer and the portable copy.</summary>
    public static readonly string? Family = Find();

    /// <summary>
    /// The package's own folder. Windows quietly moves what a Store program writes to %LocalAppData%, and then the path we
    /// show or hand to another program does not exist for it.
    /// </summary>
    public static string? DataDir => Family == null ? null
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", Family, "LocalState");

    /// <summary>For the page: no administrator rights in the Store version, so nothing that needs them.</summary>
    public static string Query => Family == null ? "" : "?store";

    private static string? Find()
    {
        try
        {
            int n = 0;
            if (GetCurrentPackageFamilyName(ref n, null) != 122 /* the name does not fit yet */) return null;
            var s = new StringBuilder(n);
            return GetCurrentPackageFamilyName(ref n, s) == 0 ? s.ToString() : null;
        }
        catch (EntryPointNotFoundException) { return null; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFamilyName(ref int length, StringBuilder? name);
}
