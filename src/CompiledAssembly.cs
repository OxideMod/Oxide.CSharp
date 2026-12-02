extern alias References;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
#if NET
using System.Runtime.Loader;
#endif
using System.Threading;
using Oxide.Core;
using Oxide.Core.CSharp;
using Oxide.Core.Logging;
using Oxide.CSharp;
using Oxide.CSharp.Common;
using Oxide.Logging;
using References::Mono.Cecil;
using References::Mono.Cecil.Cil;

namespace Oxide.Plugins
{
    public class CompiledAssembly
    {
        public CompilablePlugin[] CompilablePlugins;
        public string[] PluginNames;
        public string Name;
        public byte[] RawAssembly;
        public byte[] Symbols;
        public byte[] PatchedAssembly;
        public byte[] PatchedSymbols;
        public Assembly LoadedAssembly;
        public bool IsLoading;
        public bool IsBatch => CompilablePlugins.Length > 1;

        private List<Action<bool>> loadCallbacks = new List<Action<bool>>();
        private bool isPatching;
        private bool isLoaded;

        public CompiledAssembly(string name, CompilablePlugin[] plugins, byte[] rawAssembly, byte[] symbols)
        {
            Name = name;
            CompilablePlugins = plugins;
            RawAssembly = rawAssembly;
            PluginNames = CompilablePlugins.Select(pl => pl.Name).ToArray();
            Symbols = symbols;
        }

        private static byte[] IgnoreAccessChecks(byte[] rawAssembly)
        {
            using AssemblyResolver assemblyResolver = new();
            ReaderParameters readerParameters = new() { AssemblyResolver = assemblyResolver };
            using MemoryStream assemblyStream = new(rawAssembly);
            using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(assemblyStream, readerParameters);
            IgnoreAccessChecks(assembly);

            using MemoryStream writeAssemblyStream = new();
            assembly.Write(writeAssemblyStream);
            return writeAssemblyStream.ToArray();
        }

        private static void IgnoreAccessChecks(AssemblyDefinition assembly)
        {
            ModuleDefinition module = assembly.MainModule;
            MethodReference constructor = module.ImportReference(typeof(IgnoresAccessChecksToAttribute).GetConstructor(new[] { typeof(string) }));

            foreach (AssemblyNameReference reference in module.AssemblyReferences.ToArray())
            {
                CustomAttribute access = new(constructor);
                access.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.String, reference.Name));
                assembly.CustomAttributes.Add(access);
            }
        }

        public void LoadAssembly(Action<bool> callback)
        {
            if (isLoaded)
            {
                callback(true);
                return;
            }

            IsLoading = true;
            loadCallbacks.Add(callback);
            if (isPatching)
            {
                return;
            }

            ValidateAssembly((assembly, symbols) =>
            {
#if NET
                LoadedAssembly = AssemblyLoadContext.Default.LoadFromStream(new MemoryStream(assembly),
                    symbols == null ? null : new MemoryStream(symbols));
#else
                LoadedAssembly = Assembly.Load(assembly, symbols);
#endif
                isLoaded = true;

                foreach (Action<bool> loadingCallbacks in loadCallbacks)
                {
                    loadingCallbacks(true);
                }

                loadCallbacks.Clear();

                IsLoading = false;
            });
        }

        private void ValidateAssembly(Action<byte[], byte[]> callback)
        {
            isPatching = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    using AssemblyResolver assemblyResolver = new();
                    ReaderParameters readerParameters = new()
                    {
                        AssemblyResolver = assemblyResolver,
                        ReadSymbols = true,
                        SymbolReaderProvider = new PortablePdbReaderProvider()
                    };

                    using AssemblyDefinition baseAssembly = AssemblyDefinition.ReadAssembly(Constants.CSharpPath,
                        new ReaderParameters
                        {
                            AssemblyResolver = assemblyResolver,
                            ReadSymbols = false,
                        });

                    using MemoryStream assemblyStream = new(RawAssembly);
                    using MemoryStream symbolStream = new(Symbols);
                    readerParameters.SymbolStream = symbolStream;

                    using AssemblyDefinition assemblyDefinition =
                        AssemblyDefinition.ReadAssembly(assemblyStream, readerParameters);

                    int foundPlugins = 0;
                    int totalPlugins = CompilablePlugins.Count(p => p.CompilerErrors.Count == 0);
                    int typeCount = assemblyDefinition.MainModule.Types.Count;
                    for (int i = 0; i < typeCount; i++)
                    {
                        if (foundPlugins == totalPlugins)
                        {
                            Interface.Oxide.RootLogger.WriteDebug(LogType.Info, LogEvent.Compile, "CSharp",
                                $"Patched {foundPlugins} of {totalPlugins} plugins");

                            break;
                        }

                        try
                        {
                            TypeDefinition typeDefinition = assemblyDefinition.MainModule.Types[i];
                            if (typeDefinition.Namespace != "Oxide.Plugins" || !PluginNames.Contains(typeDefinition.Name))
                            {
                                continue;
                            }

                            foundPlugins++;

                            Interface.Oxide.RootLogger.WriteDebug(LogType.Info, LogEvent.Compile, "CSharp",
                                $"Preparing {typeDefinition.Name} for runtime patching. . .");

                            MethodDefinition? constructor =
                                typeDefinition.Methods.FirstOrDefault(methodDefinition => methodDefinition is
                                {
                                    IsStatic: false, IsConstructor: true, HasParameters: false, IsPublic: false
                                });

                            if (constructor != null)
                            {
                                CompilablePlugin? plugin =
                                    CompilablePlugins.SingleOrDefault(p => p.Name == typeDefinition.Name);
                                plugin?.CompilerErrors.Add("Primary constructor in main class must be public");
                                continue;
                            }

                            Interface.Oxide.RootLogger.WriteDebug(LogType.Info, LogEvent.Compile, "CSharp",
                                $"Patching DirectCallMethod on {typeDefinition.Name}");

                            new DirectCallMethod(assemblyDefinition.MainModule, typeDefinition, baseAssembly);
                        }
                        catch (Exception exception)
                        {
                            Interface.Oxide.LogException($"Failed to patch {assemblyDefinition.MainModule.Types[i].Name} for direct hook calls", exception);
                        }
                    }

                    if (CSharpPluginLoader.IgnoreAccessChecks)
                    {
                        IgnoreAccessChecks(assemblyDefinition);
                    }

                    using MemoryStream writeAssemblyStream = new();
                    using MemoryStream writeSymbolStream = new();

                    assemblyDefinition.Write(writeAssemblyStream, new WriterParameters
                    {
                        WriteSymbols = true,
                        SymbolStream = writeSymbolStream,
                        SymbolWriterProvider = new PortablePdbWriterProvider()
                    });

                    PatchedAssembly = writeAssemblyStream.ToArray();
                    PatchedSymbols = writeSymbolStream.ToArray();

                    Interface.Oxide.NextTick(() =>
                    {
                        isPatching = false;
                        callback(PatchedAssembly, PatchedSymbols);
                    });
                }
                catch (Exception exception)
                {
                    byte[] assembly = RawAssembly;
                    byte[] symbols = Symbols;
                    Exception? accessException = null;
                    if (CSharpPluginLoader.IgnoreAccessChecks)
                    {
                        try
                        {
                            assembly = IgnoreAccessChecks(RawAssembly);
                            symbols = null;
                        }
                        catch (Exception ex)
                        {
                            accessException = ex;
                        }
                    }

                    Interface.Oxide.NextTick(() =>
                    {
                        isPatching = false;
                        Interface.Oxide.LogException($"Failed to patch direct hook calls on {PluginNames.ToSentence()}, hooks are called through reflection", exception);
                        if (accessException != null)
                        {
                            Interface.Oxide.LogException($"Failed to allow {PluginNames.ToSentence()} access to non-public game members, they will throw when they use one", accessException);
                        }

                        callback(assembly, symbols);
                    });
                }
            });
        }
    }
}
