extern alias References;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Oxide.CompilerServices;
using Oxide.Core;
using Oxide.Core.Logging;
using Oxide.CSharp;
using Oxide.CSharp.Common;
using Oxide.Logging;
using References::Mono.Cecil;

namespace Oxide.Plugins
{
    internal class Compilation
    {
        public static Compilation? Current;
        internal static readonly object CurrentLock = new object();

        internal string name;
        internal Action<Compilation> callback;
        internal ConcurrentHashSet<CompilablePlugin> queuedPlugins;
        internal HashSet<CompilablePlugin> plugins = new HashSet<CompilablePlugin>();
        internal float startedAt;
        internal float endedAt;
        internal Hash<string, CompilerFile> references = new Hash<string, CompilerFile>();
        internal Hash<string, string> referencePaths = new Hash<string, string>();
        private readonly HashSet<string> compiledRequirements = new HashSet<string>();
        internal CompiledAssembly compiledAssembly;
        internal float duration => endedAt - startedAt;

        private string[] extensionNames;

        // Plugins that passed preparation so far, only touched by the preparation thread.
        private readonly List<CompilablePlugin> preparedPlugins = new List<CompilablePlugin>();
        private readonly List<CompilablePlugin> failedPlugins = new List<CompilablePlugin>();

        internal Compilation(Action<Compilation> callback, List<CompilablePlugin> plugins)
        {
            this.callback = callback;
            queuedPlugins = new ConcurrentHashSet<CompilablePlugin>(plugins);

            lock (CurrentLock)
            {
                Current ??= this;
            }

            int pluginCount = plugins.Count;
            for (int i = 0; i < pluginCount; i++)
            {
                CompilablePlugin plugin = plugins[i];
                plugin.CompilerErrors.Clear();
                plugin.OnCompilationStarted();
            }

            extensionNames = Interface.Oxide.GetAllExtensions().Select(ext => ext.Name).ToArray();
        }

        internal void Started()
        {
            name = (plugins.Count < 2 ? plugins.First().Name : "plugins_") + Math.Round(Interface.Oxide.Now * 10000000f) + ".dll";
        }

        internal void Completed(byte[]? rawAssembly = null, byte[]? symbols = null)
        {
            endedAt = Interface.Oxide.Now;
            if (plugins.Count > 0 && rawAssembly != null)
            {
                compiledAssembly = new CompiledAssembly(name, plugins.ToArray(), rawAssembly, symbols);
            }

            Interface.Oxide.NextTick(() => callback(this));
        }

        internal void Add(CompilablePlugin plugin)
        {
            if (!queuedPlugins.Add(plugin))
            {
                return;
            }

            plugin.Loader.PluginLoadingStarted(plugin);
            plugin.CompilerErrors.Clear();
            plugin.OnCompilationStarted();

            foreach (Core.Plugins.Plugin pl in Interface.Oxide.RootPluginManager.GetPlugins().Where(pl => pl is CSharpPlugin))
            {
                if (pl.Loader != plugin.Loader)
                {
                    continue;
                }

                CompilablePlugin loadedPlugin = plugin.Loader.GetPlugin(plugin.Directory, pl.Name);
                if (!loadedPlugin.Requires.Contains(plugin.Name))
                {
                    continue;
                }

                AddDependency(loadedPlugin);
            }
        }

        internal bool IncludesRequiredPlugin(string name)
        {
            if (compiledRequirements.Contains(name))
            {
                return true;
            }

            CompilablePlugin compilablePlugin = plugins.SingleOrDefault(pl => pl.Name == name);
            return compilablePlugin is { CompilerErrors.Count: 0 };
        }

        private bool TryTakeQueuedPlugin(out CompilablePlugin plugin)
        {
            lock (CurrentLock)
            {
                if (queuedPlugins.TryDequeue(out plugin))
                {
                    Current ??= this;
                    return true;
                }

                if (Current == this)
                {
                    Current = null;
                }

                return false;
            }
        }

        internal void Prepare(Action callback)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    references.Clear();
                    referencePaths.Clear();
                    compiledRequirements.Clear();

                    AddDefaultReferences();

                    while (TryTakeQueuedPlugin(out CompilablePlugin plugin))
                    {
                        if (!CacheScriptLines(plugin))
                        {
                            ClearScriptInfo(plugin);
                        }
                        else if (plugin.ScriptLines.Length < 1)
                        {
                            ClearScriptInfo(plugin);
                            Interface.Oxide.LogError($"Plugin file is empty: {plugin.ScriptName}.cs");
                            plugin.CompilerErrors.Add("Plugin file is empty");
                            RemovePlugin(plugin);
                        }
                        else if (!preparedPlugins.Contains(plugin))
                        {
                            preparedPlugins.Add(plugin);
                            PreparseScript(plugin);
                            ResolveReferences(plugin);
                        }

                        CacheModifiedScripts();
                    }

                    preparedPlugins.Sort((x, y) => string.Compare(x.Name, y.Name, StringComparison.Ordinal));
                    foreach (CompilablePlugin plugin in preparedPlugins)
                    {
                        plugins.Add(plugin);
                    }

                    preparedPlugins.Clear();

                    Interface.Oxide.RootLogger.WriteDebug(LogType.Info, LogEvent.Compile, "CSharp", $"Done preparing compilation: {plugins.Select(p => p.Name).ToSentence()}");

                    ReportFailures();
                    callback();
                }
                catch (Exception ex)
                {
                    Interface.Oxide.LogException("Exception while preparing plugin compilation", ex);
                    Abort($"Failed to prepare the compilation: {ex.Message}");
                }
            });
        }

        private static void ClearScriptInfo(CompilablePlugin plugin)
        {
            plugin.References.Clear();
            plugin.IncludePaths.Clear();
            plugin.Requires.Clear();
        }

        private void Abort(string error)
        {
            foreach (CompilablePlugin plugin in preparedPlugins)
            {
                plugins.Add(plugin);
            }

            preparedPlugins.Clear();

            lock (CurrentLock)
            {
                while (queuedPlugins.TryDequeue(out CompilablePlugin plugin))
                {
                    plugins.Add(plugin);
                }

                if (Current == this)
                {
                    Current = null;
                }
            }

            foreach (CompilablePlugin plugin in plugins)
            {
                plugin.CompilerErrors.Add(error);
            }

            ReportFailures();
            Completed();
        }

        // On CoreCLR the runtime's framework assemblies are referenced too and win over same-named copies in the game folder
        private void AddDefaultReferences()
        {
            bool isCoreClr = RuntimeReferences.IsCoreClr;
            List<string> gameFiles = new List<string>();

            foreach (string filename in CSharpPluginLoader.PluginReferences)
            {
                if (CSharpPluginLoader.ExcludedReferences.Contains(filename))
                {
                    continue;
                }

                string? path = FindDefaultReference(filename);
                if (path == null)
                {
                    if (!isCoreClr || !File.Exists(Path.Combine(RuntimeReferences.RuntimeDirectory, $"{filename}.dll")))
                    {
                        Interface.Oxide.RootLogger.WriteDebug(LogType.Warning, LogEvent.Compile, "CSharp", $"Default reference {filename} was not found");
                    }

                    continue;
                }

                if (isCoreClr)
                {
                    gameFiles.Add(path);
                }
                else
                {
                    references[Path.GetFileName(path)] = ReferenceFileCache.Read(path, true);
                    referencePaths[Path.GetFileName(path)] = path;
                }
            }

            if (!isCoreClr)
            {
                return;
            }

            string runtimeDirectory = RuntimeReferences.RuntimeDirectory;
            foreach (string path in RuntimeReferences.GetFrameworkReferencePaths(runtimeDirectory, gameFiles))
            {
                if (CSharpPluginLoader.ExcludedReferences.Contains(Path.GetFileNameWithoutExtension(path)))
                {
                    continue;
                }

                // Framework assemblies are sent as they are, game folder files are publicized as before
                bool isFramework = string.Equals(Path.GetDirectoryName(path), runtimeDirectory, StringComparison.OrdinalIgnoreCase);
                references[Path.GetFileName(path)] = ReferenceFileCache.Read(path, !isFramework);
                referencePaths[Path.GetFileName(path)] = path;
            }
        }

        private static string? FindDefaultReference(string filename)
        {
            string fileNameDll = ResolveReferencePath($"{filename}.dll");
            if (File.Exists(fileNameDll))
            {
                return fileNameDll;
            }

            string fileNameExe = Path.Combine(Interface.Oxide.ExtensionDirectory, $"{filename}.exe");
            if (File.Exists(fileNameExe))
            {
                return fileNameExe;
            }

            string rootExe = Path.Combine(Interface.Oxide.RootDirectory, $"{filename}.exe");
            if (File.Exists(rootExe))
            {
                return rootExe;
            }

            return null;
        }

        private static string ResolveReferencePath(string fileName)
        {
            string userPath = Path.Combine(Interface.Oxide.UserExtensionDirectory, fileName);
            if (!Core.Extensions.ExtensionManager.IsOxideExtension(Path.GetFileNameWithoutExtension(fileName)) && File.Exists(userPath))
            {
                return userPath;
            }

            string path = Path.Combine(Interface.Oxide.ExtensionDirectory, fileName);
            if (File.Exists(path))
            {
                return path;
            }

            foreach (string directory in CSharpPluginLoader.ReferenceDirectories)
            {
                string candidate = Path.Combine(directory, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return path;
        }

        private void PreparseScript(CompilablePlugin plugin)
        {
            plugin.References.Clear();
            plugin.IncludePaths.Clear();
            plugin.Requires.Clear();

            bool parsingNamespace = false;
            int scriptLineCount = plugin.ScriptLines.Length;
            for (int i = 0; i < scriptLineCount; i++)
            {
                string line = plugin.ScriptLines[i].Trim();
                if (line.IndexOf(Constants.UmodNamespace, StringComparison.InvariantCultureIgnoreCase) >= 0)
                {
                    Interface.Oxide.LogError($"Plugin {plugin.ScriptName}.cs is a uMod plugin, not an Oxide plugin. Please downgrade to the Oxide version if available.");
                    plugin.CompilerErrors.Add($"Plugin {plugin.ScriptName}.cs is a uMod plugin, not an Oxide plugin. Please downgrade to the Oxide version if available.");
                    RemovePlugin(plugin);
                    return;
                }

                if (line.Length < 1)
                {
                    continue;
                }

                Match match;
                if (parsingNamespace)
                {
                    // Skip opening brace at the top of the namespace block & class custom attributes
                    if (line.StartsWith("[") || line.StartsWith("{"))
                    {
                        continue;
                    }

                    // Detect main plugin class name
                    match = Constants.MainPluginClassNameRegex.Match(line);
                    if (!match.Success)
                    {
                        break;
                    }

                    string className = match.Groups[1].Value;
                    if (className != plugin.Name)
                    {
                        Interface.Oxide.LogError($"Plugin filename {plugin.ScriptName}.cs must match the main class {className} (should be {className}.cs)");
                        plugin.CompilerErrors.Add($"Plugin filename {plugin.ScriptName}.cs must match the main class {className} (should be {className}.cs)");
                        RemovePlugin(plugin);
                    }

                    break;
                }

                // Include explicit plugin dependencies defined by magic comments in script
                match = Constants.RequiresTextRegex.Match(line);
                if (match.Success)
                {
                    string dependencyName = match.Groups[1].Value;
                    plugin.Requires.Add(dependencyName);
                    if (!File.Exists(Path.Combine(plugin.Directory, $"{dependencyName}.cs")))
                    {
                        if (AddCompiledDependency(plugin, dependencyName))
                        {
                            continue;
                        }

                        Interface.Oxide.LogError($"{plugin.Name} plugin requires missing dependency: {dependencyName}");
                        plugin.CompilerErrors.Add($"Missing dependency: {dependencyName}");
                        RemovePlugin(plugin);
                        return;
                    }

                    CompilablePlugin dependencyPlugin = CSharpPluginLoader.GetCompilablePlugin(plugin.Directory, dependencyName);
                    AddDependency(dependencyPlugin);
                    continue;
                }

                // Include explicit references defined by magic comments in script
                match = Constants.ReferenceTextRegex.Match(line);
                if (match.Success)
                {
                    string result = match.Groups[1].Value;
                    if (CSharpPluginLoader.IgnoredReferencePrefixes.Any(prefix => result.StartsWith(prefix, StringComparison.Ordinal)) &&
                        !File.Exists(ResolveReferencePath($"{result}.dll")) && !(RuntimeReferences.IsCoreClr && references.ContainsKey($"{result}.dll")))
                    {
                        Interface.Oxide.LogWarning("Ignored '// Reference: {0}' in plugin '{1}', no such assembly", result, plugin.Name);
                        continue;
                    }

                    if (!result.StartsWith("Oxide.") && !result.Contains("Newtonsoft.Json") && !result.Contains("protobuf-net"))
                    {
                        AddReference(plugin, result);
                        Interface.Oxide.LogInfo("Added '// Reference: {0}' in plugin '{1}'", result, plugin.Name);
                    }
                    else
                    {
                        Interface.Oxide.LogWarning("Ignored unnecessary '// Reference: {0}' in plugin '{1}'", result, plugin.Name);
                    }

                    continue;
                }

                // Include implicit references detected from using statements in script
                match = Constants.ImplicitReferenceTextRegex.Match(line);
                if (match.Success)
                {
                    AddReference(plugin, match.Groups[1].Value);
                    continue;
                }

                // Start parsing the Oxide.Plugins namespace contents
                if (line.IndexOf(Constants.OxideNamespace, StringComparison.InvariantCultureIgnoreCase) >= 0)
                {
                    parsingNamespace = true;
                }
            }
        }

        private void ResolveReferences(CompilablePlugin plugin)
        {
            foreach (string reference in plugin.References)
            {
                Match match = Constants.PluginReferenceRegex.Match(reference);
                if (!match.Success)
                {
                    continue;
                }

                string fullName = match.Groups[1].Value;
                string name = match.Groups[2].Value;
                if (extensionNames.Contains(name))
                {
                    continue;
                }

                if (Directory.Exists(Constants.IncludePath))
                {
                    string includeFilePath = Path.Combine(Constants.IncludePath, $"Ext.{name}.cs");
                    if (File.Exists(includeFilePath))
                    {
                        plugin.IncludePaths.Add(includeFilePath);
                        continue;
                    }
                }

                string message = $"{fullName} is referenced by {plugin.Name} plugin but is not loaded";
                Interface.Oxide.LogError(message);
                plugin.CompilerErrors.Add(message);
                RemovePlugin(plugin);
            }
        }

        private bool AddCompiledDependency(CompilablePlugin plugin, string dependencyName)
        {
            string path = Path.Combine(plugin.Directory, $"{dependencyName}.dll");
            if (!File.Exists(path))
            {
                return false;
            }

            byte[]? rawAssembly = CompiledPluginFile.ReadAssembly(path);
            if (rawAssembly == null)
            {
                return false;
            }

            string fileName = $"{dependencyName}.dll";
            references[fileName] = CompilerFile.FromBytes(fileName, rawAssembly);
            referencePaths[fileName] = path;
            compiledRequirements.Add(dependencyName);
            Interface.Oxide.NextTick(() => CompiledPluginLoader.LoadRequirement(dependencyName));
            return true;
        }

        private void AddDependency(CompilablePlugin plugin)
        {
            if (plugin.IsLoading || plugins.Contains(plugin) || queuedPlugins.Contains(plugin))
            {
                return;
            }

            Add(plugin);
        }

        private void AddReference(CompilablePlugin plugin, string assemblyNameString)
        {
            string path = ResolveReferencePath($"{assemblyNameString}.dll");
            if (RuntimeReferences.IsCoreClr && references.ContainsKey($"{assemblyNameString}.dll"))
            {
                // Already referenced from the runtime directory, which wins over the game folder
                plugin.References.Add(assemblyNameString);
                return;
            }

            if (!File.Exists(path))
            {
                if (assemblyNameString.StartsWith("Oxide."))
                {
                    plugin.References.Add(assemblyNameString);
                    return;
                }

                Interface.Oxide.LogError($"Assembly referenced by {plugin.Name} plugin does not exist: {assemblyNameString}.dll");
                plugin.CompilerErrors.Add($"Referenced assembly does not exist: {assemblyNameString}");
                RemovePlugin(plugin);
                return;
            }

            using AssemblyDefinition? assemblyDefinition = AssemblyDefinition.ReadAssembly(path);
            if (assemblyDefinition == null)
            {
                Interface.Oxide.LogError($"Assembly referenced by {plugin.Name} plugin is invalid: {assemblyNameString}.dll");
                plugin.CompilerErrors.Add($"Referenced assembly is invalid: {assemblyNameString}");
                RemovePlugin(plugin);
                return;
            }

            string assemblyName = assemblyDefinition.Name.Name;

            AddReference(plugin, assemblyName, $"{assemblyName}.dll");

            // Include references made by the referenced assembly
            int referenceCount = assemblyDefinition.MainModule.AssemblyReferences.Count;
            for (int i = 0; i < referenceCount; i++)
            {
                AssemblyNameReference reference = assemblyDefinition.MainModule.AssemblyReferences[i];
                // TODO: Fix Oxide.References to avoid these and other dependency conflicts
                if (reference.Name.StartsWith("Newtonsoft.Json") || CSharpPluginLoader.ExcludedReferences.Contains(reference.Name))
                {
                    continue;
                }

                string referenceString = $"{reference.Name}.dll";
                string referencePath = ResolveReferencePath(referenceString);
                if (RuntimeReferences.IsCoreClr && references.ContainsKey(referenceString))
                {
                    AddReference(plugin, reference.Name, referenceString);
                    continue;
                }

                if (!File.Exists(referencePath))
                {
                    Interface.Oxide.LogWarning($"Reference {reference.Name}.dll from {assemblyName}.dll not found");
                    continue;
                }

                AddReference(plugin, reference.Name, referenceString);
            }
        }

        private void AddReference(CompilablePlugin plugin, string reference, string referenceString)
        {
            if (!references.ContainsKey(referenceString))
            {
                Interface.Oxide.RootLogger.WriteDebug(LogType.Info, LogEvent.Compile, "CSharp",
                    $"{reference} has been added as a reference");

                string referencePath = ResolveReferencePath(referenceString);
                references[referenceString] = ReferenceFileCache.Read(referencePath, true);
                referencePaths[referenceString] = referencePath;
            }

            plugin.References.Add(reference);
        }

        private bool CacheScriptLines(CompilablePlugin plugin)
        {
            if (File.Exists(plugin.ScriptPath))
            {
                plugin.CheckLastModificationTime();
                if (plugin.LastCachedScriptAt == plugin.LastModifiedAt)
                {
                    return true;
                }
            }

            byte[]? data = PluginFileReader.ReadBytes(plugin.ScriptPath, plugin.Name);
            if (data == null)
            {
                if (File.Exists(plugin.ScriptPath))
                {
                    Interface.Oxide.LogError("Script is still in use by another application: {0}", plugin.Name);
                    plugin.CompilerErrors.Add("Plugin file is in use by another application");
                }
                else
                {
                    Interface.Oxide.LogWarning("Script no longer exists: {0}", plugin.Name);
                    plugin.CompilerErrors.Add("Plugin file was deleted");
                }

                RemovePlugin(plugin);
                return false;
            }

            using StreamReader streamReader = new StreamReader(new MemoryStream(data));
            List<string> lines = new List<string>();
            while (!streamReader.EndOfStream)
            {
                lines.Add(streamReader.ReadLine());
            }

            plugin.ScriptLines = lines.ToArray();
            plugin.ScriptEncoding = streamReader.CurrentEncoding;
            plugin.LastCachedScriptAt = plugin.LastModifiedAt;

            if (preparedPlugins.Remove(plugin))
            {
                queuedPlugins.Add(plugin);
            }

            return true;
        }

        private void CacheModifiedScripts()
        {
            CompilablePlugin[] modifiedPlugins =
                preparedPlugins.Where(plugin => plugin.ScriptLines == null || plugin.HasBeenModified() ||
                                    plugin.LastCachedScriptAt != plugin.LastModifiedAt).ToArray();

            if (modifiedPlugins.Length < 1)
            {
                return;
            }

            int modifiedPluginCount = modifiedPlugins.Length;
            for (int i = 0; i < modifiedPluginCount; i++)
            {
                CompilablePlugin plugin = modifiedPlugins[i];
                CacheScriptLines(plugin);
            }

            Thread.Sleep(100);
            CacheModifiedScripts();
        }

        private void RemovePlugin(CompilablePlugin plugin)
        {
            if (plugin.LastCompiledAt == default)
            {
                return;
            }

            plugin.LastCompiledAt = default;
            queuedPlugins.Remove(plugin);
            preparedPlugins.Remove(plugin);
            failedPlugins.Add(plugin);
        }

        private void ReportFailures()
        {
            if (failedPlugins.Count == 0)
            {
                return;
            }

            CompilablePlugin[] failed = failedPlugins.ToArray();
            failedPlugins.Clear();
            Interface.Oxide.NextTick(() =>
            {
                foreach (CompilablePlugin plugin in failed)
                {
                    try
                    {
                        plugin.OnCompilationFailed();
                    }
                    catch (Exception ex)
                    {
                        Interface.Oxide.LogException($"Exception while reporting the failed compilation of {plugin.Name}", ex);
                    }
                }
            });
        }
    }
}
