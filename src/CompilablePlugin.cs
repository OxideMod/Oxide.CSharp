using System;
using System.Reflection;
using Oxide.Core;

namespace Oxide.Plugins
{
    public class CompilablePlugin : CompilableFile
    {
        public CompiledAssembly LastGoodAssembly;
        public bool IsLoading;

        public CompilablePlugin(CSharpExtension extension, CompiledPluginLoader loader, string directory, string name) : base(extension, loader, directory, name)
        {
        }

        protected override void OnLoadingStarted() => Loader.PluginLoadingStarted(this);

        protected override void OnCompilationRequested() => Loader.CompilationRequested(this);

        internal void LoadPlugin(Action<CSharpPlugin> callback = null)
        {
            if (CompiledAssembly == null)
            {
                Interface.Oxide.LogError("Load called before a compiled assembly exists: {0}", Name);
                return;
            }

            LoadCallback = callback;

            CompiledAssembly.LoadAssembly(loaded =>
            {
                if (!loaded)
                {
                    InitFailed($"Unable to load {ScriptName}");
                    return;
                }

                if (CompilerErrors.Count > 0)
                {
                    InitFailed($"Unable to load {ScriptName}. {CompilerErrors.JoinValues(Environment.NewLine)}");
                    return;
                }

                Type type;
                try
                {
                    type = CompiledAssembly.LoadedAssembly.GetType($"Oxide.Plugins.{Name}");
                }
                catch (Exception ex)
                {
                    InitFailed($"Unable to load {ScriptName}. {ex}");
                    return;
                }

                if (type == null)
                {
                    InitFailed($"Unable to find main plugin class: {Name}");
                    return;
                }

                if (!typeof(CSharpPlugin).IsAssignableFrom(type))
                {
                    InitFailed("Main plugin class is not assignable to `CSharpPlugin`");
                    return;
                }

                CSharpPlugin plugin;
                try
                {
                    plugin = Activator.CreateInstance(type) as CSharpPlugin;
                }
                catch (MissingMethodException)
                {
                    InitFailed($"Main plugin class should not have a constructor defined: {Name}");
                    return;
                }
                catch (TargetInvocationException invocationException)
                {
                    Exception ex = invocationException.InnerException;
                    InitFailed($"Unable to load {ScriptName}. {ex}");
                    return;
                }
                catch (Exception ex)
                {
                    InitFailed($"Unable to load {ScriptName}. {ex}");
                    return;
                }

                if (plugin == null)
                {
                    InitFailed($"Plugin assembly failed to load: {ScriptName}");
                    return;
                }

                if (!plugin.SetPluginInfo(ScriptName, ScriptPath))
                {
                    InitFailed();
                    return;
                }

                plugin.Watcher = Loader.Watcher;
                plugin.Loader = Loader;

                if (!Interface.Oxide.PluginLoaded(plugin))
                {
                    InitFailed();
                    return;
                }

                if (!CompiledAssembly.IsBatch)
                {
                    LastGoodAssembly = CompiledAssembly;
                }

                callback?.Invoke(plugin);
            });
        }

        internal override void OnCompilationStarted()
        {
            base.OnCompilationStarted();

            // Enqueue compilation of any plugins which depend on this plugin
            foreach (Core.Plugins.Plugin plugin in Interface.Oxide.RootPluginManager.GetPlugins())
            {
                if (plugin is not CSharpPlugin)
                {
                    continue;
                }

                if (plugin.Loader is not CompiledPluginLoader loader)
                {
                    continue;
                }

                CompilablePlugin compilablePlugin = loader.GetPlugin(Directory, plugin.Name);
                if (!compilablePlugin.Requires.Contains(Name))
                {
                    continue;
                }

                compilablePlugin.CompiledAssembly = null;
                loader.Load(compilablePlugin);
            }
        }

        protected override void InitFailed(string message = null)
        {
            base.InitFailed(message);
            if (LastGoodAssembly == null || !LastGoodAssembly.IsBindingCurrent())
            {
                Interface.Oxide.LogInfo("No previous version to rollback plugin: {0}", ScriptName);
                return;
            }
            if (CompiledAssembly == LastGoodAssembly)
            {
                Interface.Oxide.LogInfo("Previous version of plugin failed to load: {0}", ScriptName);
                return;
            }
            Interface.Oxide.LogInfo("Rolling back plugin to last good version: {0}", ScriptName);
            CompiledAssembly = LastGoodAssembly;
            CompilerErrors.Clear();
            LoadPlugin();
        }
    }
}
