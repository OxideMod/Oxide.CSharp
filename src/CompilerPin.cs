using System.Linq;

namespace Oxide.CSharp
{
    // The compiler build this extension was built against, from the Oxide.Compiler.Manifest package.
    internal static class CompilerPin
    {
        public static readonly string Version = Read("CompilerVersion");
        public static readonly string Folder = Read("CompilerFolder");
        public static readonly string WinFile = Read("CompilerWinFile");
        public static readonly string WinSha256 = Read("CompilerWinSha256");
        public static readonly string LinuxFile = Read("CompilerLinuxFile");
        public static readonly string LinuxSha256 = Read("CompilerLinuxSha256");

        private static string Read(string key)
        {
            return typeof(CompilerPin).Assembly.Metadata(key).FirstOrDefault() ?? string.Empty;
        }
    }
}
