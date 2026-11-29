extern alias References;
using Oxide.Core;
using Oxide.CSharp.Common;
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
        if (_mscorlib == null || assemblyNameReference.Name != "System.Private.CoreLib")
        {
            return _resolver.Resolve(assemblyNameReference);
        }

        Interface.Oxide.RootLogger.WriteDebug(Core.Logging.LogType.Warning,
            new Logging.LogEvent(50, "Resolve"), "Resolver",
            "Redirecting reference to System.Private.CoreLib to mscorlib");

        return _mscorlib;
    }

    public AssemblyDefinition Resolve(AssemblyNameReference assemblyNameReference, ReaderParameters readerParameters)
    {
        if (_mscorlib == null || assemblyNameReference.Name != "System.Private.CoreLib")
        {
            return _resolver.Resolve(assemblyNameReference, readerParameters);
        }

        Interface.Oxide.RootLogger.WriteDebug(Core.Logging.LogType.Warning,
            new Logging.LogEvent(50, "Resolve"), "Resolver",
            "Redirecting reference to System.Private.CoreLib to mscorlib");

        return _mscorlib;
    }

    public void Dispose()
    {
        _resolver.Dispose();
        _mscorlib?.Dispose();
    }
}
