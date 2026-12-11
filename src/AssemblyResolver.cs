extern alias References;
using Oxide.Core;
using Oxide.CSharp.Common;
using Oxide.Plugins;
using References::Mono.Cecil;

namespace Oxide.CSharp;

internal class AssemblyResolver : IAssemblyResolver
{
    private readonly DefaultAssemblyResolver _resolver;

    // Only under Mono/.NET Framework, where System.Private.CoreLib is redirected to the game's mscorlib
    private readonly AssemblyDefinition? _mscorlib;

    public AssemblyResolver()
    {
        _resolver = new DefaultAssemblyResolver();
        _resolver.AddSearchDirectory(Interface.Oxide.ExtensionDirectory);
        _resolver.AddSearchDirectory(Interface.Oxide.UserExtensionDirectory);
        foreach (string directory in CSharpPluginLoader.ReferenceDirectories)
        {
            _resolver.AddSearchDirectory(directory);
        }

        if (RuntimeReferences.IsCoreClr)
        {
            _resolver.AddSearchDirectory(RuntimeReferences.RuntimeDirectory);
        }
        else
        {
            _mscorlib = AssemblyDefinition.ReadAssembly(Constants.MscorlibPath);
        }
    }

    public AssemblyDefinition Resolve(AssemblyNameReference assemblyNameReference)
    {
        return IsRedirected(assemblyNameReference) ? _mscorlib! : _resolver.Resolve(assemblyNameReference);
    }

    public AssemblyDefinition Resolve(AssemblyNameReference assemblyNameReference, ReaderParameters readerParameters)
    {
        return IsRedirected(assemblyNameReference) ? _mscorlib! : _resolver.Resolve(assemblyNameReference, readerParameters);
    }

    private bool IsRedirected(AssemblyNameReference assemblyNameReference)
    {
        return _mscorlib != null && assemblyNameReference.Name == "System.Private.CoreLib";
    }

    public void Dispose()
    {
        _resolver.Dispose();
        _mscorlib?.Dispose();
    }
}
