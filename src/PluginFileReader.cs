using System;
using System.IO;
using System.Threading;
using Oxide.Core;
using Oxide.Core.Plugins;

namespace Oxide.CSharp
{
    internal static class PluginFileReader
    {
        private const int MaxAttempts = 600;

        public static byte[]? ReadBytes(string path, string name)
        {
            if (Environment.CurrentManagedThreadId == Plugin.MainThreadId)
            {
                throw new InvalidOperationException("Plugin files must not be read on the main thread");
            }

            for (int attempt = 0; attempt < MaxAttempts; attempt++)
            {
                try
                {
                    return File.ReadAllBytes(path);
                }
                catch (IOException)
                {
                    if (!File.Exists(path))
                    {
                        return null;
                    }

                    if (attempt == 0)
                    {
                        Interface.Oxide.LogWarning("Waiting for another application to stop using script: {0}", name);
                    }

                    Thread.Sleep(50);
                }
            }

            return null;
        }
    }
}
