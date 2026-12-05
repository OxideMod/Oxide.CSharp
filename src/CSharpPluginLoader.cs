using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Oxide.Core;
using Oxide.Core.Plugins.Watchers;
using Oxide.CSharp;
using Oxide.CSharp.Common;

namespace Oxide.Plugins
{
    public class CSharpPluginLoader : CompiledPluginLoader
    {
        public static string[] DefaultReferences = { "mscorlib", "Oxide.Core", "Oxide.CSharp", "Oxide.Common", "System", "System.Core", "System.Data", "System.Xml" };
        public static HashSet<string> PluginReferences = new(DefaultReferences);
        public static bool IgnoreAccessChecks;
        public static List<string> ReferenceDirectories = new();
        public static HashSet<string> ExcludedReferences = new(StringComparer.OrdinalIgnoreCase);
        public static HashSet<string> IgnoredReferencePrefixes = new();
        public static CSharpPluginLoader Instance;

        private static readonly string[] AssemblyBlacklist = { "Newtonsoft.Json", "protobuf-net", "websocket-sharp" };

        private readonly List<CompilablePlugin> _compilationQueue = new List<CompilablePlugin>();
        private readonly CompilerService _compiler;

        public override string FileExtension => ".cs";

        internal override FSWatcher Watcher => Extension.Watcher;

        protected override bool ReusesUnchangedAssembly => true;

        public CSharpPluginLoader(CSharpExtension extension) : base(extension)
        {
            Instance = this;
            _compiler = new CompilerService();
        }

        public static CompilablePlugin GetCompilablePlugin(string directory, string name)
        {
            return Instance.GetPlugin(directory, name);
        }

        public void OnModLoaded()
        {
            _compiler.Precheck();

            // Include references to all loaded game extensions and any assemblies they reference
            foreach (Core.Extensions.Extension extension in Interface.Oxide.GetAllExtensions())
            {
                if (extension == null || !extension.IsCoreExtension && !extension.IsGameExtension)
                {
                    continue;
                }

                Assembly assembly = extension.GetType().Assembly;
                PluginReferences.Add(assembly.GetName().Name);

                foreach (AssemblyName reference in assembly.GetReferencedAssemblies())
                {
                    if (!AssemblyBlacklist.Contains(reference.Name))
                    {
                        PluginReferences.Add(reference.Name);
                    }
                }
            }
        }

        public override IEnumerable<string> ScanDirectory(string directory)
        {
            return _compiler.Installed ? base.ScanDirectory(directory) : Enumerable.Empty<string>();
        }

        public override void Reload(string directory, string name)
        {
            if (Constants.IncludeRegex.Match(directory).Success)
            {
                name = $"Oxide.{name}";
                foreach (CompilablePlugin plugin in GetPlugins())
                {
                    if (!plugin.References.Contains(name))
                    {
                        continue;
                    }

                    Interface.Oxide.LogInfo($"Reloading {plugin.Name} because it references updated include file: {name}");
                    plugin.LastModifiedAt = DateTime.Now;
                    Load(plugin);
                }
                return;
            }

            base.Reload(directory, name);
        }

        public override void CompilationRequested(CompilablePlugin plugin)
        {
            lock (Compilation.CurrentLock)
            {
                Compilation? current = Compilation.Current;
                if (current != null)
                {
                    current.Add(plugin);
                    return;
                }
            }

            if (_compilationQueue.Count < 1)
            {
                Interface.Oxide.NextTick(() =>
                {
                    List<CompilablePlugin> compilablePlugins = new List<CompilablePlugin>(_compilationQueue);
                    _compilationQueue.Clear();
                    CompileAssembly(compilablePlugins);
                });
            }

            _compilationQueue.Add(plugin);
        }

        private void CompileAssembly(List<CompilablePlugin> plugins)
        {
            _compiler.Compile(plugins, compilation =>
            {
                List<string> compiledPlugins = new List<string>();
                foreach (CompilablePlugin plugin in compilation.plugins)
                {
                    if (compilation.compiledAssembly == null || plugin.CompilerErrors.Count > 0)
                    {
                        plugin.OnCompilationFailed();
                        string errors = plugin.CompilerErrors.JoinValues(Environment.NewLine);
                        GetPluginErrors(plugin.Name).Add($"Failed to compile:{Environment.NewLine}{errors}");
                        Interface.Oxide.LogError($"Error while compiling {plugin.ScriptName}:{Environment.NewLine}{errors}");
                        continue;
                    }

                    Interface.Oxide.UnloadPlugin(plugin.Name);
                    plugin.OnCompilationSucceeded(compilation.compiledAssembly);
                    compiledPlugins.Add(plugin.Name);
                }

                if (compiledPlugins.Count > 0)
                {
                    string verb = compiledPlugins.Count > 1 ? "were" : "was";
                    Interface.Oxide.LogInfo($"{compiledPlugins.JoinValues(", ")} {verb} compiled successfully in {Math.Round(compilation.duration * 1000f)}ms");
                }
            });
        }

        public void OnShutdown() => _compiler.Shutdown();
    }
}
