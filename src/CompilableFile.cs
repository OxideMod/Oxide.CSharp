using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Oxide.Core;

namespace Oxide.Plugins
{
    public class CompilableFile
    {
        private static object compileLock = new object();

        public CSharpExtension Extension;
        public CompiledPluginLoader Loader;
        public string Name;
        public string Directory;
        public string ScriptName;
        public string ScriptPath;
        public string[] ScriptLines;
        public Encoding ScriptEncoding;
        public HashSet<string> Requires = new HashSet<string>();
        public HashSet<string> References = new HashSet<string>();
        public HashSet<string> IncludePaths = new HashSet<string>();
        public readonly HashSet<string> CompilerErrors;
        public CompiledAssembly CompiledAssembly;
        public DateTime LastModifiedAt;
        public DateTime LastCachedScriptAt;
        public DateTime LastCompiledAt;
        public bool IsCompilationNeeded;

        protected Action<CSharpPlugin> LoadCallback;
        protected Action<bool> CompileCallback;
        protected float CompilationQueuedAt;

        private bool isCompiling;

        public byte[] ScriptSource => ScriptEncoding.GetBytes(ScriptLines.JoinValues(Environment.NewLine));

        public CompilableFile(CSharpExtension extension, CompiledPluginLoader loader, string directory, string name)
        {
            Extension = extension;
            Loader = loader;
            Directory = directory;
            ScriptName = name;
            ScriptPath = Path.Combine(Directory, $"{ScriptName}{loader.FileExtension}");
            Name = Regex.Replace(ScriptName, "_", "");
            CompilerErrors = new HashSet<string>();
            CheckLastModificationTime();
        }

        internal void Compile(Action<bool> callback)
        {
            lock (compileLock)
            {
                if (CompilationQueuedAt > 0f)
                {
                    float ago = Interface.Oxide.Now - CompilationQueuedAt;
                    Interface.Oxide.LogDebug($"Plugin compilation is already queued: {ScriptName} ({ago:0.000} ago)");
                    return;
                }
                OnLoadingStarted();
                if (CompiledAssembly != null && !HasBeenModified())
                {
                    if (CompiledAssembly.IsLoading || !CompiledAssembly.IsBatch || CompiledAssembly.CompilablePlugins.All(pl => pl.IsLoading))
                    {
                        callback(true);
                        return;
                    }
                }
                IsCompilationNeeded = true;
                CompileCallback = callback;
                CompilationQueuedAt = Interface.Oxide.Now;
                OnCompilationRequested();
            }
        }

        internal virtual void OnCompilationStarted()
        {
            LastCompiledAt = LastModifiedAt;
            isCompiling = true;
        }

        internal void OnCompilationSucceeded(CompiledAssembly compiledAssembly)
        {
            if (!isCompiling)
            {
                Interface.Oxide.LogWarning($"Ignored unexpected plugin compilation: {Name}");
                return;
            }

            isCompiling = false;
            IsCompilationNeeded = false;
            CompilationQueuedAt = 0f;
            CompiledAssembly = compiledAssembly;
            CompileCallback?.Invoke(true);
        }

        internal void OnCompilationFailed()
        {
            if (!isCompiling)
            {
                Interface.Oxide.LogWarning($"Ignored unexpected plugin compilation failure: {Name}");
                return;
            }

            isCompiling = false;
            CompilationQueuedAt = 0f;
            LastCompiledAt = default(DateTime);
            CompileCallback?.Invoke(false);
            IsCompilationNeeded = false;
        }

        internal bool HasBeenModified()
        {
            DateTime lastModifiedAt = LastModifiedAt;
            CheckLastModificationTime();
            return LastModifiedAt != lastModifiedAt;
        }

        internal void CheckLastModificationTime()
        {
            if (!File.Exists(ScriptPath))
            {
                LastModifiedAt = default(DateTime);
                return;
            }
            DateTime modifiedTime = GetLastModificationTime();
            if (modifiedTime != default(DateTime))
            {
                LastModifiedAt = modifiedTime;
            }
        }

        internal DateTime GetLastModificationTime()
        {
            try
            {
                return File.GetLastWriteTime(ScriptPath);
            }
            catch (IOException ex)
            {
                Interface.Oxide.LogError("IOException while checking plugin: {0} ({1})", ScriptName, ex.Message);
                return default(DateTime);
            }
        }

        protected virtual void OnLoadingStarted()
        {
        }

        protected virtual void OnCompilationRequested()
        {
        }

        protected virtual void InitFailed(string message = null)
        {
            if (message != null)
            {
                Interface.Oxide.LogError(message);
            }

            LoadCallback?.Invoke(null);
        }
    }
}
