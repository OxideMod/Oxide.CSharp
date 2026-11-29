using System;
using System.Collections.Generic;
using System.IO;
using Oxide.CompilerServices;
using Oxide.Core;
using Oxide.Publicize;
#if DEBUG
using Oxide.Core.Logging;
#endif

namespace Oxide.CSharp.CompilerStream
{
    // Reference files keyed by full path. A file is read again only when its last write time changes.
    internal static class ReferenceFileCache
    {
        private sealed class Entry
        {
            public CompilerFile File = null!;
            public DateTime LastWriteTimeUtc;
            public bool KeepCached;
        }

        private static readonly Dictionary<string, Entry> Files = new Dictionary<string, Entry>(StringComparer.InvariantCultureIgnoreCase);

        // A file that fails to publicize is read (and fails) again every cycle, so it is only logged once
        private static readonly HashSet<string> ReportedPublicizeFailures = new HashSet<string>(StringComparer.InvariantCultureIgnoreCase);

        public static CompilerFile? Read(string directory, string fileName)
        {
            return Read(Path.Combine(directory, fileName), true);
        }

        // The file is only publicized when publicizing is also enabled in the compiler config
        public static CompilerFile? Read(string fullPath, bool publicize)
        {
            bool exists = File.Exists(fullPath);
            DateTime lastWriteTimeUtc = default;
            if (exists)
            {
                lastWriteTimeUtc = File.GetLastWriteTimeUtc(fullPath);
            }

            lock (Files)
            {
                if (Files.TryGetValue(fullPath, out Entry? cached) && (!exists || cached.LastWriteTimeUtc == lastWriteTimeUtc))
                {
                    return cached.File;
                }
            }

            if (!exists)
            {
                return null;
            }

            byte[]? data = File.ReadAllBytes(fullPath);
            bool isPatched = false;
            if (publicize && (Interface.Oxide.Config.Compiler.Publicize ?? false) && !IsIgnored(Path.GetFileName(fullPath)))
            {
                data = Publicizer.Run(data, CreatePublicizeOptions(fullPath), out isPatched);
                if (isPatched && data != null)
                {
                    WritePublicized(fullPath, data);
                }
            }

            if (data == null)
            {
                return null;
            }

            Entry entry = new Entry();
            entry.File = CompilerFile.FromBytes(Path.GetFileName(fullPath), data);
            entry.LastWriteTimeUtc = lastWriteTimeUtc;
            entry.KeepCached = isPatched;

            lock (Files)
            {
                Files[fullPath] = entry;
            }

            return entry.File;
        }

        // Publicized files stay cached, the rest is dropped. Returns the removed paths.
        public static List<string> RemoveExpired()
        {
            List<string> removed = new List<string>();
            lock (Files)
            {
                foreach (KeyValuePair<string, Entry> file in Files)
                {
                    if (!file.Value.KeepCached)
                    {
                        removed.Add(file.Key);
                    }
                }

                foreach (string key in removed)
                {
                    Files.Remove(key);
                }
            }

            return removed;
        }

        // Plugin developers set OXIDE_PUBLICIZEROUTPUT to a folder to get the publicized files for their IDE
        private static void WritePublicized(string fullPath, byte[] data)
        {
            string outputDirectory = EnvironmentHelper.GetVariable("PublicizerOutput");
            if (string.IsNullOrEmpty(outputDirectory))
            {
                return;
            }

            string fileName = Path.GetFileName(fullPath);
            try
            {
                File.WriteAllBytes(Path.Combine(outputDirectory, fileName), data);
            }
            catch (Exception exception)
            {
                Interface.Oxide.LogException($"Failed to write the publicized {fileName} to {outputDirectory}", exception);
            }
        }

        // Folders the publicizer resolves the reference's own dependencies from
        private static string[] GetSearchDirectories(string? referenceDirectory)
        {
            HashSet<string> directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddDirectory(directories, referenceDirectory);
            if (RuntimeReferences.IsCoreClr)
            {
                AddDirectory(directories, RuntimeReferences.RuntimeDirectory);
            }

            AddDirectory(directories, Interface.Oxide.ExtensionDirectory);

            string[] result = new string[directories.Count];
            directories.CopyTo(result);
            return result;
        }

        private static void AddDirectory(HashSet<string> directories, string? directory)
        {
            if (!string.IsNullOrEmpty(directory))
            {
                directories.Add(directory!);
            }
        }

        private static bool IsIgnored(string fileName)
        {
            foreach (string prefix in PublicizerDefaults.IgnoredAssemblies)
            {
                if (fileName.StartsWith(prefix, StringComparison.InvariantCultureIgnoreCase))
                {
                    return true;
                }
            }

            List<string> configured = Interface.Oxide.Config.Compiler.IgnoredPublicizerReferences;
            if (configured == null)
            {
                return false;
            }

            foreach (string prefix in configured)
            {
                if (fileName.StartsWith(prefix, StringComparison.InvariantCultureIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static PublicizeOptions CreatePublicizeOptions(string fullPath)
        {
            return new PublicizeOptions
            {
                SearchDirectories = GetSearchDirectories(Path.GetDirectoryName(fullPath)),
#if DEBUG
                Log = message => Interface.Oxide.RootLogger.WriteDebug(LogType.Info, Logging.LogEvent.Patch, "Publicizer", message),
#endif
                OnError = (assemblyName, exception) => ReportPublicizeFailure(fullPath, assemblyName, exception)
            };
        }

        private static void ReportPublicizeFailure(string fullPath, string assemblyName, Exception exception)
        {
            lock (ReportedPublicizeFailures)
            {
                if (!ReportedPublicizeFailures.Add(fullPath))
                {
                    return;
                }
            }

            Interface.Oxide.LogException($"[CSharp] Failed to publicize {assemblyName} ({fullPath}); further failures for this file are not logged", exception);
        }
    }
}
