using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Oxide.Core;
using Oxide.Core.Extensions;
using Oxide.Core.Plugins.Watchers;

namespace Oxide.Plugins
{
    public class CSharpExtension : Extension
    {
        internal static Assembly Assembly = Assembly.GetExecutingAssembly();
        internal static AssemblyName AssemblyName = Assembly.GetName();
        internal static VersionNumber AssemblyVersion = new VersionNumber(AssemblyName.Version.Major, AssemblyName.Version.Minor, AssemblyName.Version.Build);
        internal static string AssemblyAuthors = ((AssemblyCompanyAttribute)Attribute.GetCustomAttribute(Assembly, typeof(AssemblyCompanyAttribute), false)).Company;

        public override bool IsCoreExtension => true;

        public override string Name => "CSharp";

        public override string Author => AssemblyAuthors;

        public override VersionNumber Version => AssemblyVersion;

        public FSWatcher Watcher { get; private set; }

        public FSWatcher CompiledWatcher { get; private set; }

        private CSharpPluginLoader loader;
        private CompiledPluginLoader compiledLoader;

        public CSharpExtension(ExtensionManager manager) : base(manager)
        {
            if (Environment.OSVersion.Platform == PlatformID.Unix)
            {
                string extDir = Interface.Oxide.ExtensionDirectory;
                string configPath = Path.Combine(extDir, "Oxide.References.dll.config");
                if (!File.Exists(configPath) || (new[] { "target=\"x64", "target=\"./x64" }.Any(File.ReadAllText(configPath).Contains)))
                {
                    File.WriteAllText(configPath, $"<configuration>\n<dllmap dll=\"MonoPosixHelper\" target=\"{extDir}/x86/libMonoPosixHelper.so\" os=\"!windows,osx\" wordsize=\"32\" />\n" +
                        $"<dllmap dll=\"MonoPosixHelper\" target=\"{extDir}/x64/libMonoPosixHelper.so\" os=\"!windows,osx\" wordsize=\"64\" />\n</configuration>");
                }
            }
        }

        public override void Load()
        {
            loader = new CSharpPluginLoader(this);
            Manager.RegisterPluginLoader(loader);
            compiledLoader = new CompiledPluginLoader(this);
            Manager.RegisterPluginLoader(compiledLoader);

            Interface.Oxide.OnFrame(OnFrame);
        }

        public override void LoadPluginWatchers(string pluginDirectory)
        {
            Watcher = new FSWatcher(pluginDirectory, "*.cs");
            Manager.RegisterPluginChangeWatcher(Watcher);
            CompiledWatcher = new FSWatcher(pluginDirectory, "*.dll");
            Manager.RegisterPluginChangeWatcher(CompiledWatcher);
        }

        public override void OnModLoad() => loader.OnModLoaded();

        public override void OnShutdown()
        {
            base.OnShutdown();
            loader.OnShutdown();
        }

        private void OnFrame(float delta)
        {
            object[] args = new object[] { delta };
            CallOnFrame(loader, args);
            CallOnFrame(compiledLoader, args);
        }

        private static void CallOnFrame(CompiledPluginLoader pluginLoader, object[] args)
        {
            foreach (System.Collections.Generic.KeyValuePair<string, Core.Plugins.Plugin> kv in pluginLoader.LoadedPlugins)
            {
                CSharpPlugin plugin = kv.Value as CSharpPlugin;
                if (plugin != null && plugin.HookedOnFrame)
                {
                    plugin.CallHook("OnFrame", args);
                }
            }
        }
    }
}
