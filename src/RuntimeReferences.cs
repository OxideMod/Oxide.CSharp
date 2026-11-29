using System;
using System.Collections.Generic;
using System.IO;
#if NET
using System.Reflection.PortableExecutable;
#else
using System.Reflection;
#endif
using System.Runtime.InteropServices;

namespace Oxide.CSharp
{
    internal static class RuntimeReferences
    {
        public static bool IsCoreClr { get; } = DetectCoreClr(RuntimeInformation.FrameworkDescription);

        public static string RuntimeDirectory { get; } = Path.GetDirectoryName(typeof(object).Assembly.Location) ?? string.Empty;

        // Every managed DLL of the runtime, then the game folder files the runtime doesn't have:
        // the runtime copy wins over a game folder copy
        public static IReadOnlyList<string> GetFrameworkReferencePaths(string runtimeDir, IEnumerable<string> gameDirFiles)
        {
            List<string> result = new List<string>();
            HashSet<string> runtimeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string[] runtimeFiles = Directory.GetFiles(runtimeDir, "*.dll");
            Array.Sort(runtimeFiles, StringComparer.OrdinalIgnoreCase);
            foreach (string path in runtimeFiles)
            {
                if (!IsManagedAssembly(path))
                {
                    continue;
                }

                result.Add(path);
                runtimeNames.Add(Path.GetFileNameWithoutExtension(path));
            }

            foreach (string path in gameDirFiles)
            {
                if (runtimeNames.Contains(Path.GetFileNameWithoutExtension(path)))
                {
                    continue;
                }

                result.Add(path);
            }

            return result;
        }

        private static bool DetectCoreClr(string frameworkDescription)
        {
            return frameworkDescription.StartsWith(".NET ", StringComparison.Ordinal) &&
                   !frameworkDescription.StartsWith(".NET Framework", StringComparison.Ordinal);
        }

        // Native images (no CLI metadata) and files that aren't PE images at all can't be referenced
        private static bool IsManagedAssembly(string path)
        {
            try
            {
#if NET
                using FileStream stream = File.OpenRead(path);
                using PEReader reader = new PEReader(stream);
                return reader.HasMetadata;
#else
                // System.Reflection.Metadata isn't available to these targets; reading the name fails the same way
                AssemblyName.GetAssemblyName(path);
                return true;
#endif
            }
            catch (BadImageFormatException)
            {
                return false;
            }
        }
    }
}
