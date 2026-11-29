using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Oxide.CompilerServices;
using Oxide.Core;
using Oxide.Core.Extensions;
using Oxide.Core.Logging;
using Oxide.CSharp.Common;
using Oxide.CSharp.CompilerStream;
using Oxide.Logging;
using Oxide.Plugins;

namespace Oxide.CSharp
{
    internal class CompilerService
    {
        private readonly CompilerBinary _binary;
        private readonly CompilerLaunchOptions _options;
        private readonly CompilerHost _host;
        private Core.Libraries.Timer.TimerInstance _idleTimer;
        private string[] _preprocessor = new string[0];
        private int _lastId;

        public bool Installed
        {
            get { return _binary.Exists; }
        }

        public CompilerService(Extension extension)
        {
            string filePath = Path.Combine(Interface.Oxide.RootDirectory, "Oxide.Compiler");
            string remoteFile;
            string sha256;

            switch (Environment.OSVersion.Platform)
            {
                case PlatformID.Win32NT:
                case PlatformID.Win32S:
                case PlatformID.Win32Windows:
                    filePath += ".exe";
                    remoteFile = CompilerPin.WinFile;
                    sha256 = CompilerPin.WinSha256;
                    break;
                case PlatformID.Unix:
                    remoteFile = CompilerPin.LinuxFile;
                    sha256 = CompilerPin.LinuxSha256;
                    break;
                default:
                    throw new PlatformNotSupportedException("macOS is not supported for the compiler");
            }

            string baseUrl = EnvironmentHelper.GetVariable("Compiler:DownloadUrl");
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                baseUrl = Constants.DefaultCompilerBaseUrl;
            }

            _binary = new CompilerBinary(filePath, CompilerBinary.BuildUrl(baseUrl, CompilerPin.Folder, remoteFile), sha256);

            _options = new CompilerLaunchOptions();
            _options.CompilerPath = filePath;
            _options.LibraryDirectory = Interface.Oxide.ExtensionDirectory;
            _options.PrepareBinary = PrepareStart;
#if DEBUG
            _options.Verbosity = "debug";
#endif

            _host = new CompilerHost(_options);
            _host.SessionStarted += OnSessionStarted;
            _host.SessionEnded += OnSessionEnded;
        }

        internal bool Precheck()
        {
            _preprocessor = BuildPreprocessor();

            // Plugins are only scanned when the compiler is installed, so a missing one is fetched right away.
            // An existing one is verified when the compiler starts, off the main thread
            if (_binary.Exists)
            {
                return true;
            }

            return _binary.Prepare(false);
        }

        internal void Compile(List<CompilablePlugin> plugins, Action<Compilation> callback)
        {
            ResetIdleTimer();
            Compilation compilation = new Compilation(_lastId++, callback, plugins);
            compilation.Prepare(() => Send(compilation));
        }

        internal void Shutdown()
        {
            Stop("framework shutting down").Wait(TimeSpan.FromSeconds(15));
        }

        private Task Stop(string reason)
        {
            Interface.Oxide.LogInfo($"Shutting down compiler because {reason}");
            return _host.StopAsync();
        }

        private void Send(Compilation compilation)
        {
            if (compilation.plugins.Count < 1)
            {
                return;
            }

            compilation.Started();

            CompilerData data = BuildCompilerData(compilation);
            if (data == null)
            {
                Interface.Oxide.LogError("Compilation job contained no valid plugins");
                compilation.Completed();
                return;
            }

            int timeoutSeconds = Math.Max(60, compilation.plugins.Count * 5);
            CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));

            compilation.startedAt = Interface.Oxide.Now;
            _host.CompileAsync(data, timeout.Token).ContinueWith(task =>
            {
                timeout.Dispose();
                Interface.Oxide.NextTick(() => OnCompiled(compilation, task));
            });
        }

        private CompilerData BuildCompilerData(Compilation compilation)
        {
            HashSet<string> includedFiles = new HashSet<string>();
            List<CompilerFile> sourceFiles = new List<CompilerFile>();

            foreach (CompilablePlugin plugin in compilation.plugins)
            {
                string name = Path.GetFileName(plugin.ScriptPath ?? plugin.ScriptName);
                byte[] scriptSource = plugin.ScriptSource;
                if (scriptSource == null || scriptSource.Length == 0)
                {
                    plugin.CompilerErrors.Add("No data contained in .cs file");
                    Log(LogType.Error, $"Ignoring plugin {name}, file is empty");
                    continue;
                }

                foreach (string include in plugin.IncludePaths)
                {
                    if (!includedFiles.Add(include))
                    {
                        Interface.Oxide.LogWarning($"Tried to include {include} but it has already been added to the compilation");
                        continue;
                    }

                    byte[] includeSource = File.ReadAllBytes(include);
                    if (includeSource.Length == 0)
                    {
                        Interface.Oxide.LogWarning($"Ignoring include {Path.GetFileName(include)}, file is empty");
                        continue;
                    }

                    sourceFiles.Add(CompilerFile.FromBytes(Path.GetFileName(include), includeSource));
                }

                Log(LogType.Info, $"Adding plugin {name} to compilation project");
                sourceFiles.Add(CompilerFile.FromBytes(plugin.ScriptPath ?? plugin.ScriptName, scriptSource));
            }

            if (sourceFiles.Count == 0)
            {
                return null;
            }

            CompilerData data = new CompilerData();
            data.SourceFiles = sourceFiles.ToArray();
            data.ReferenceFiles = compilation.references.Values.Where(file => file != null).ToArray();
            data.Preprocessor = _preprocessor;
            data.Debug = Debugger.IsAttached;
            return data;
        }

        private void OnCompiled(Compilation compilation, Task<CompilationResult> task)
        {
            if (task.IsCanceled)
            {
                Fail(compilation, "Timed out waiting for the compiler");
            }
            else if (task.IsFaulted)
            {
                Fail(compilation, task.Exception.GetBaseException().Message);
            }
            else
            {
                ApplyResult(compilation, task.Result);
            }

            ResetIdleTimer();
        }

        private void ApplyResult(Compilation compilation, CompilationResult result)
        {
            compilation.endedAt = Interface.Oxide.Now;
            Log(LogType.Info, $"Compiler returned data for compilation {compilation.name} (Took: {Math.Round(compilation.duration * 1000f)}ms) | Errors: {result.Errors.Length}");

            foreach (CompilerError error in result.Errors)
            {
                CompilablePlugin plugin = compilation.plugins.SingleOrDefault(pl => pl.ScriptName == error.File);
                if (plugin == null)
                {
                    Interface.Oxide.LogError($"Unable to resolve script error to {error.File}: {error.Message}");
                    continue;
                }

                string[] missingRequirements = plugin.Requires.Where(name => !compilation.IncludesRequiredPlugin(name)).ToArray();
                if (missingRequirements.Length > 0)
                {
                    plugin.CompilerErrors.Add($"Missing dependencies: {missingRequirements.JoinValues(',')}");
                }
                else
                {
                    plugin.CompilerErrors.Add(error.Message);
                }
            }

            if (result.Data.Length == 0)
            {
                compilation.Completed();
                return;
            }

            byte[] symbols = result.Symbols.Length == 0 ? null : result.Symbols;
            compilation.Completed(result.Data, symbols);
        }

        private static void Fail(Compilation compilation, string error)
        {
            foreach (CompilablePlugin plugin in compilation.plugins)
            {
                plugin.CompilerErrors.Add(error);
            }

            compilation.Completed();
        }

        // Called by the host on a pool thread before every compiler start.
        private bool PrepareStart(bool verifyBinary)
        {
            _options.LogFile = Path.Combine(Interface.Oxide.LogDirectory, $"oxide.compiler_{DateTime.Now:yyyy-MM-dd}.log");
            return _binary.Prepare(verifyBinary);
        }

        private void OnSessionStarted(CompilerSessionStarted started)
        {
            Interface.Oxide.LogInfo($"[CSharp] Started Oxide.Compiler v{started.CompilerVersion} in {Math.Round(started.StartupTime.TotalMilliseconds)}ms");
        }

        private void OnSessionEnded(CompilerSessionEnded ended)
        {
            switch (ended.Reason)
            {
                case CompilerSessionEndReason.Stopped:
                    Interface.Oxide.LogInfo("Compiler shutdown completed");
                    break;
                case CompilerSessionEndReason.StartFailed:
                    LogStartFailure(ended.Exception);
                    break;
                case CompilerSessionEndReason.Outdated:
                    Interface.Oxide.LogError($"[CSharp] The compiler speaks another protocol version (exit code {ended.ExitCode}), it is verified again before the next start");
                    break;
                case CompilerSessionEndReason.CorruptFrame:
                    Interface.Oxide.LogError($"[CSharp] The compiler connection was corrupted (exit code {ended.ExitCode})");
                    break;
                default:
                    LogCrash(ended.ExitCode);
                    break;
            }

            foreach (string key in ReferenceFileCache.RemoveExpired())
            {
                Log(LogType.Info, $"Removing cached dependency {Path.GetFileName(key)}");
            }
        }

        private void LogStartFailure(Exception exception)
        {
            Interface.Oxide.LogException("Exception while starting compiler", exception);
            if (_binary.FilePath.Contains("'"))
            {
                Interface.Oxide.LogError("Server directory path contains an apostrophe, compiler will not work until path is renamed");
            }
            else if (Environment.OSVersion.Platform == PlatformID.Unix)
            {
                Interface.Oxide.LogError("Compiler may not be set as executable; chmod +x or 0744/0755 required");
            }

            Win32Exception win32Exception = exception as Win32Exception;
            if (win32Exception != null)
            {
                Interface.Oxide.LogError($"Win32 NativeErrorCode: {win32Exception.NativeErrorCode} ErrorCode: {win32Exception.ErrorCode}");
            }
        }

        private static void LogCrash(int? exitCode)
        {
            Interface.Oxide.LogError($"[CSharp] The compiler was closed unexpectedly (exit code {exitCode})");

            string envPath = Environment.GetEnvironmentVariable("PATH");
            string libraryPath = Path.Combine(Interface.Oxide.ExtensionDirectory, ".dotnet");
            if (string.IsNullOrEmpty(envPath) || !envPath.Contains(libraryPath))
            {
                Log(LogType.Warning, $"PATH does not contain path to compiler dependencies: {libraryPath}");
            }
            else
            {
                Log(LogType.Warning, "User running server may not have the proper permissions or install is missing files");
            }
        }

        private void ResetIdleTimer()
        {
            _idleTimer?.Destroy();

            if (!Interface.Oxide.Config.Compiler.IdleShutdown)
            {
                return;
            }

            _idleTimer = Interface.Oxide.GetLibrary<Core.Libraries.Timer>().Once(Interface.Oxide.Config.Compiler.IdleTimeout, OnIdle);
        }

        private void OnIdle()
        {
            if (_host.PendingCompilations > 0)
            {
                ResetIdleTimer();
                return;
            }

            Stop("idle shutdown");
        }

        private string[] BuildPreprocessor()
        {
            HashSet<string> preprocessors = new HashSet<string>();
            preprocessors.Add("OXIDE");
            preprocessors.Add("OXIDEMOD");

            IEnumerable<Extension> extensions = Interface.Oxide.GetAllExtensions();

            Extension gameExtension = extensions.SingleOrDefault(extension => extension.IsGameExtension);
            if (gameExtension != null)
            {
                string name = gameExtension.Name.ToUpperInvariant();
                string branch = gameExtension.Branch?.ToUpperInvariant() ?? "PUBLIC";
                preprocessors.Add(EscapeSymbolName(name));
                preprocessors.Add(EscapeSymbolName(name + "_" + branch));

                if (gameExtension.Version != default)
                {
                    preprocessors.Add(EscapeSymbolName(name + "_" + gameExtension.Version));
                    preprocessors.Add(EscapeSymbolName(name + "_" + gameExtension.Version + "_" + branch));
                }
            }

            foreach (Extension extension in extensions)
            {
                try
                {
                    string prefix = $"{extension.Name.ToUpper()}_EXT";
                    foreach (string directive in extension.GetPreprocessorDirectives())
                    {
                        if (!extension.IsGameExtension && !extension.IsCoreExtension && !directive.StartsWith(prefix))
                        {
                            Interface.Oxide.LogWarning("Missing extension preprocessor prefix '{0}' for directive '{1}' (by extension '{2}')", prefix, directive, extension.Name);
                        }

                        preprocessors.Add(EscapeSymbolName(directive));
                    }
                }
                catch (Exception exception)
                {
                    Interface.Oxide.LogException($"An error occurred processing preprocessor directives for extension `{extension.Name}`", exception);
                }
            }

            foreach (string directive in Interface.Oxide.Config.Compiler.PreprocessorDirectives)
            {
                preprocessors.Add(directive);
            }

            if (Interface.Oxide.Config.Compiler.Publicize ?? false)
            {
                preprocessors.Add("OXIDE_PUBLICIZED");
            }

            // The symbols an SDK build defines for a .NET target, so plugins can tell the host runtime apart
            if (RuntimeReferences.IsCoreClr)
            {
                int major = Environment.Version.Major;
                preprocessors.Add("NET");
                preprocessors.Add("NETCOREAPP");
                preprocessors.Add($"NET{major}_0");
                for (int version = 5; version <= major; version++)
                {
                    preprocessors.Add($"NET{version}_0_OR_GREATER");
                }
            }

            return preprocessors.ToArray();
        }

        // Git branches and versions can hold characters that aren't allowed in a #define symbol.
        private static string EscapeSymbolName(string name)
        {
            return Constants.SymbolEscapeRegex.Replace(name, "_");
        }

        private static void Log(LogType type, string message)
        {
            Interface.Oxide.RootLogger.WriteDebug(type, LogEvent.Compile, "CSharp", message, null);
        }
    }
}
