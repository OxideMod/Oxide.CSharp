extern alias References;
using System;
using System.Collections.Generic;
using System.IO;
using Oxide.Core;
using Oxide.Core.Extensions;
using References::Mono.Cecil;
using References::Mono.Cecil.Cil;

namespace Oxide.CSharp
{
    internal sealed class CompiledPluginFile
    {
        public byte[] RawAssembly = new byte[0];
        public byte[]? Symbols;
        public List<string> Requires = new List<string>();
        public string? Error;

        public static CompiledPluginFile Read(string path)
        {
            try
            {
                return ReadFile(path);
            }
            catch (BadImageFormatException)
            {
                return Failed("Plugin file is not a valid assembly");
            }
            catch (Exception exception)
            {
                return Failed(exception.Message);
            }
        }

        private static CompiledPluginFile Failed(string error)
        {
            CompiledPluginFile file = new CompiledPluginFile();
            file.Error = error;
            return file;
        }

        public static byte[]? ReadAssembly(string path)
        {
            try
            {
                return ReadAssembly(path, out _);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static byte[]? ReadAssembly(string path, out string error)
        {
            error = string.Empty;
            byte[]? data = PluginFileReader.ReadBytes(path, Path.GetFileNameWithoutExtension(path));
            if (data == null)
            {
                error = File.Exists(path) ? "Plugin file is in use by another application" : "Plugin file was deleted";
                return null;
            }

            string[] references = { Path.GetDirectoryName(path) ?? string.Empty, Interface.Oxide.UserExtensionDirectory };
            foreach (Extension extension in Interface.Oxide.GetAllExtensions())
            {
                data = extension.FixAssembly(path, data, references);
                if (data == null)
                {
                    error = "Plugin uses what this server does not have";
                    return null;
                }
            }

            return data;
        }

        private static CompiledPluginFile ReadFile(string path)
        {
            byte[]? data = ReadAssembly(path, out string error);
            if (data == null)
            {
                return Failed(error);
            }

            string name = Path.GetFileNameWithoutExtension(path);
            string directory = Path.GetDirectoryName(path) ?? string.Empty;
            CompiledPluginFile file = new CompiledPluginFile();
            file.RawAssembly = data;
            file.Symbols = ReadSymbols(Path.ChangeExtension(path, ".pdb"));

            using AssemblyResolver resolver = new AssemblyResolver();
            AssemblyDefinition definition;
            try
            {
                definition = ReadDefinition(data, file.Symbols, resolver);
            }
            catch (Exception) when (file.Symbols != null)
            {
                file.Symbols = null;
                definition = ReadDefinition(data, null, resolver);
            }

            using AssemblyDefinition assemblyDefinition = definition;

            file.ReadRequirements(assemblyDefinition, name, directory, resolver);
            return file;
        }

        private void ReadRequirements(AssemblyDefinition assemblyDefinition, string name, string directory, AssemblyResolver resolver)
        {
            HashSet<string> loadedNames = GetLoadedAssemblyNames();
            List<string> missing = new List<string>();
            foreach (AssemblyNameReference reference in assemblyDefinition.MainModule.AssemblyReferences)
            {
                if (File.Exists(Path.Combine(directory, $"{reference.Name}.dll")))
                {
                    Requires.Add(reference.Name);
                }
                else if (!IsAvailable(reference, loadedNames, resolver))
                {
                    missing.Add(reference.Name);
                }
            }

            if (missing.Count > 0)
            {
                Interface.Oxide.LogWarning($"{name}.dll references assemblies that were not found: {string.Join(", ", missing)}");
            }
        }

        private static bool IsAvailable(AssemblyNameReference reference, HashSet<string> loadedNames, AssemblyResolver resolver)
        {
            return loadedNames.Contains(reference.Name)
                   || File.Exists(Path.Combine(Interface.Oxide.UserExtensionDirectory, $"{reference.Name}.dll"))
                   || CanResolve(resolver, reference);
        }

        private static byte[]? ReadSymbols(string path)
        {
            try
            {
                return File.Exists(path) ? File.ReadAllBytes(path) : null;
            }
            catch (IOException)
            {
                return null;
            }
        }

        private static AssemblyDefinition ReadDefinition(byte[] data, byte[]? symbols, AssemblyResolver resolver)
        {
            ReaderParameters readerParameters = new ReaderParameters();
            readerParameters.AssemblyResolver = resolver;
            readerParameters.ReadingMode = ReadingMode.Immediate;
            if (symbols != null)
            {
                readerParameters.ReadSymbols = true;
                readerParameters.SymbolReaderProvider = new PortablePdbReaderProvider();
                readerParameters.SymbolStream = new MemoryStream(symbols);
            }

            return AssemblyDefinition.ReadAssembly(new MemoryStream(data), readerParameters);
        }

        private static HashSet<string> GetLoadedAssemblyNames()
        {
            HashSet<string> names = new HashSet<string>();
            foreach (System.Reflection.Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                string? name = assembly.GetName().Name;
                if (name != null)
                {
                    names.Add(name);
                }
            }

            return names;
        }

        private static bool CanResolve(AssemblyResolver resolver, AssemblyNameReference reference)
        {
            try
            {
                return resolver.Resolve(reference) != null;
            }
            catch (AssemblyResolutionException)
            {
                return false;
            }
        }
    }
}
