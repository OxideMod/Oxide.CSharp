using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Oxide.Core;
using Oxide.Core.Logging;
using Oxide.Core.Plugins;
using Oxide.Core.Plugins.Watchers;
using Oxide.CSharp;
using Oxide.Logging;

namespace Oxide.Plugins
{
    public class CompiledPluginLoader : PluginLoader
    {
        protected readonly CSharpExtension Extension;

        private static int imageCount;

        private readonly Dictionary<string, CompilablePlugin> plugins = new Dictionary<string, CompilablePlugin>();
        private Core.Libraries.Timer timer { get; } = Interface.Oxide.GetLibrary<Core.Libraries.Timer>();

        public override string FileExtension => ".dll";

        internal virtual FSWatcher Watcher => Extension.CompiledWatcher;

        protected virtual bool ReusesUnchangedAssembly => false;

        public CompiledPluginLoader(CSharpExtension extension)
        {
            Extension = extension;
        }

        internal CompilablePlugin GetPlugin(string directory, string name)
        {
            string className = Regex.Replace(name, "_", "");
            lock (plugins)
            {
                if (!plugins.TryGetValue(className, out CompilablePlugin? plugin))
                {
                    plugin = new CompilablePlugin(Extension, this, directory, name);
                    plugins[className] = plugin;
                }

                return plugin;
            }
        }

        internal static List<CompiledPluginLoader> GetLoaders()
        {
            List<CompiledPluginLoader> loaders = new List<CompiledPluginLoader>();
            foreach (PluginLoader loader in Interface.Oxide.GetPluginLoaders())
            {
                if (loader is CompiledPluginLoader compiledLoader)
                {
                    loaders.Add(compiledLoader);
                }
            }

            return loaders;
        }

        internal static bool IsPluginLoaded(string name)
        {
            foreach (PluginLoader loader in Interface.Oxide.GetPluginLoaders())
            {
                if (loader.LoadedPlugins.ContainsKey(name))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsPluginLoading(string name)
        {
            foreach (PluginLoader loader in Interface.Oxide.GetPluginLoaders())
            {
                if (loader.LoadingPlugins.Contains(name))
                {
                    return true;
                }
            }

            return false;
        }

        internal static void LoadRequirement(string name)
        {
            if (!IsPluginLoaded(name) && !IsPluginLoading(name))
            {
                Interface.Oxide.LoadPlugin(name);
            }
        }

        internal static Dictionary<string, string> GetLoadedImages()
        {
            Dictionary<string, string> images = new Dictionary<string, string>();
            foreach (CompiledPluginLoader loader in GetLoaders())
            {
                foreach (CompilablePlugin plugin in loader.GetPlugins())
                {
                    CompiledAssembly? assembly = plugin.LastGoodAssembly;
                    if (assembly?.ImageName == null)
                    {
                        continue;
                    }

                    Plugin? loaded = Interface.Oxide.RootPluginManager.GetPlugin(plugin.ScriptName);
                    if (loaded != null && loaded.GetType().Assembly == assembly.LoadedAssembly)
                    {
                        images[plugin.ScriptName] = assembly.ImageName;
                    }
                }
            }

            return images;
        }

        private static CompilablePlugin? FindPlugin(string name)
        {
            string className = Regex.Replace(name, "_", "");
            foreach (CompiledPluginLoader loader in GetLoaders())
            {
                lock (loader.plugins)
                {
                    if (loader.plugins.TryGetValue(className, out CompilablePlugin? plugin) && (plugin.IsLoading || loader.LoadedPlugins.ContainsKey(plugin.ScriptName)))
                    {
                        return plugin;
                    }
                }
            }

            return null;
        }

        private static bool RequiresPlugin(CompilablePlugin plugin, string name, HashSet<string> visited)
        {
            foreach (string requirement in plugin.Requires)
            {
                if (requirement == name)
                {
                    return true;
                }

                if (!visited.Add(requirement))
                {
                    continue;
                }

                CompilablePlugin? required = FindPlugin(requirement);
                if (required != null && !required.IsCompilationNeeded && RequiresPlugin(required, name, visited))
                {
                    return true;
                }
            }

            return false;
        }

        protected CompilablePlugin[] GetPlugins()
        {
            lock (plugins)
            {
                return plugins.Values.ToArray();
            }
        }

        private bool HasConflictingFile(string directory, string name)
        {
            foreach (PluginLoader loader in Interface.Oxide.GetPluginLoaders())
            {
                if (loader != this && loader.ScanDirectory(directory).Contains(name))
                {
                    return true;
                }
            }

            return false;
        }

        private void ResetAssembly(CompilablePlugin plugin)
        {
            if (!ReusesUnchangedAssembly || plugin.CompiledAssembly != null && !plugin.CompiledAssembly.IsBindingCurrent())
            {
                plugin.CompiledAssembly = null;
            }
        }

        public override Plugin Load(string directory, string name)
        {
            CompilablePlugin compilablePlugin = GetPlugin(directory, name);
            if (compilablePlugin.IsLoading)
            {
                Interface.Oxide.RootLogger.WriteDebug(LogType.Warning, LogEvent.Compile, "CSharp", $"Load requested for plugin which is already loading: {compilablePlugin.Name}");
                return null;
            }

            ResetAssembly(compilablePlugin);
            if (LoadedPlugins.ContainsKey(compilablePlugin.Name))
            {
                // Attempt to compile the plugin before unloading the old version
                timer.Once(0.5f, () => Load(compilablePlugin));
            }
            else
            {
                Load(compilablePlugin);
            }

            return null;
        }

        public override void Reload(string directory, string name)
        {
            if (HasConflictingFile(directory, name))
            {
                Interface.Oxide.LogError("Could not load plugin '{0}' (multiple plugin with that name)", name);
                return;
            }

            CompilablePlugin compilablePlugin = GetPlugin(directory, name);
            if (compilablePlugin.IsLoading)
            {
                Interface.Oxide.RootLogger.WriteDebug(LogType.Warning, LogEvent.Compile, "CSharp", $"Reload requested for plugin which is already loading: {compilablePlugin.Name}");
                return;
            }

            // Attempt to compile the plugin before unloading the old version
            ResetAssembly(compilablePlugin);
            Load(compilablePlugin);
        }

        public override void Unloading(Plugin pluginBase)
        {
            CSharpPlugin plugin = pluginBase as CSharpPlugin;
            if (plugin == null)
            {
                return;
            }

            LoadedPlugins.Remove(plugin.Name);

            // Unload plugins which require this plugin first
            foreach (CompiledPluginLoader loader in GetLoaders())
            {
                foreach (CompilablePlugin compilablePlugin in loader.GetPlugins())
                {
                    if (compilablePlugin.Requires.Contains(plugin.Name) && loader.LoadedPlugins.ContainsKey(compilablePlugin.ScriptName))
                    {
                        Interface.Oxide.UnloadPlugin(compilablePlugin.Name);
                    }
                }
            }
        }

        public void Load(CompilablePlugin plugin)
        {
            PluginLoadingStarted(plugin);

            plugin.Compile(compiled =>
            {
                if (!compiled)
                {
                    PluginLoadingCompleted(plugin);
                    return;
                }

                IEnumerable<string> loadedLoadingRequirements = plugin.Requires.Where(r => IsPluginLoaded(r) && IsPluginLoading(r));
                foreach (string loadedPlugin in loadedLoadingRequirements)
                {
                    Interface.Oxide.UnloadPlugin(loadedPlugin);
                }

                IEnumerable<string> missingRequirements = plugin.Requires.Where(r => !IsPluginLoaded(r));
                if (missingRequirements.Any())
                {
                    IEnumerable<string> loadingRequirements = plugin.Requires.Where(r => IsPluginLoading(r));
                    if (RequiresPlugin(plugin, plugin.Name, new HashSet<string>()))
                    {
                        Interface.Oxide.LogError($"{plugin.Name} plugin requires itself through its dependencies: {plugin.Requires.ToSentence()}");
                        GetPluginErrors(plugin.Name).Add("Requires itself through its dependencies");
                        PluginLoadingCompleted(plugin);
                    }
                    else if (loadingRequirements.Any())
                    {
                        Interface.Oxide.RootLogger.WriteDebug(LogType.Info, LogEvent.Compile, "CSharp",
                            $"{plugin.Name} plugin is waiting for requirements to be loaded: {loadingRequirements.ToSentence()}");
                    }
                    else
                    {
                        string sentence = missingRequirements.ToSentence();
                        Interface.Oxide.LogError($"{plugin.Name} plugin requires missing dependencies: {sentence}");
                        GetPluginErrors(plugin.Name).Add($"Missing dependencies: {sentence}");
                        PluginLoadingCompleted(plugin);
                    }
                }
                else
                {
                    Interface.Oxide.UnloadPlugin(plugin.Name);
                    plugin.LoadPlugin(pl =>
                    {
                        if (pl != null)
                        {
                            LoadedPlugins[pl.Name] = pl;
                        }

                        PluginLoadingCompleted(plugin);
                    });
                }
            });
        }

        public virtual void CompilationRequested(CompilablePlugin plugin)
        {
            plugin.CompilerErrors.Clear();
            plugin.OnCompilationStarted();
            ThreadPool.QueueUserWorkItem(_ => ReadFile(plugin));
        }

        private void ReadFile(CompilablePlugin plugin)
        {
            CompiledPluginFile file = CompiledPluginFile.Read(plugin.ScriptPath);
            Interface.Oxide.NextTick(() => OnFileRead(plugin, file));
        }

        private void OnFileRead(CompilablePlugin plugin, CompiledPluginFile file)
        {
            if (file.Error != null)
            {
                plugin.CompilerErrors.Add(file.Error);
                plugin.OnCompilationFailed();
                GetPluginErrors(plugin.Name).Add($"Failed to load: {file.Error}");
                Interface.Oxide.LogError($"Error while loading {plugin.ScriptName}.dll: {file.Error}");
                return;
            }

            plugin.Requires.Clear();
            foreach (string requirement in file.Requires)
            {
                plugin.Requires.Add(requirement);
                LoadRequirement(requirement);
            }

            string imageName = $"{plugin.ScriptName}_{Interlocked.Increment(ref imageCount)}";
            CompiledAssembly compiledAssembly = new CompiledAssembly($"{imageName}.dll", new[] { plugin }, file.RawAssembly, file.Symbols);
            compiledAssembly.ImageName = imageName;
            Interface.Oxide.UnloadPlugin(plugin.Name);
            plugin.OnCompilationSucceeded(compiledAssembly);
        }

        public void PluginLoadingStarted(CompilablePlugin plugin)
        {
            // Let the Oxide core know that this plugin will be loading asynchronously
            if (!LoadingPlugins.Contains(plugin.Name))
            {
                LoadingPlugins.Add(plugin.Name);
            }

            plugin.IsLoading = true;
        }

        private void PluginLoadingCompleted(CompilablePlugin plugin)
        {
            LoadingPlugins.Remove(plugin.Name);
            plugin.IsLoading = false;

            foreach (CompiledPluginLoader loader in GetLoaders())
            {
                foreach (string loadingName in loader.LoadingPlugins.ToArray())
                {
                    CompilablePlugin loadingPlugin = loader.GetPlugin(plugin.Directory, loadingName);
                    if (!loadingPlugin.IsLoading || loadingPlugin.IsCompilationNeeded || !loadingPlugin.Requires.Contains(plugin.Name))
                    {
                        continue;
                    }

                    loader.Load(loadingPlugin);
                }
            }
        }
    }
}
