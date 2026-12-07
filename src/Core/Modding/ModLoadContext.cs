using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace Ludots.Core.Modding
{
    internal sealed class ModLoadContext : AssemblyLoadContext
    {
        private readonly List<AssemblyDependencyResolver> _resolvers = new();
        private readonly Dictionary<string, Assembly> _managedAssembliesByPath = new(StringComparer.Ordinal);
        private readonly HashSet<string> _registeredMainAssemblyPaths = new(StringComparer.Ordinal);
        private readonly HashSet<string> _processSharedAssemblyNames;
        private Func<AssemblyName, Assembly>? _sharedAssemblyResolver;

        public ModLoadContext(
            Func<AssemblyName, Assembly> sharedAssemblyResolver,
            IEnumerable<string> processSharedAssemblyNames) : base(isCollectible: true)
        {
            _sharedAssemblyResolver = sharedAssemblyResolver;
            _processSharedAssemblyNames = processSharedAssemblyNames == null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(
                    processSharedAssemblyNames.Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim()),
                    StringComparer.Ordinal);
            Unloading += static context => ((ModLoadContext)context).ReleaseUnloadRoots();
        }

        // The runtime pins an unloading context with a strong handle until no object references its
        // assemblies. Anything this context still references (its assemblies, the host resolver that
        // reaches mod-registered callbacks) would close that loop and keep the context, and the whole
        // engine behind the resolver, alive forever.
        private void ReleaseUnloadRoots()
        {
            _sharedAssemblyResolver = null;
            _managedAssembliesByPath.Clear();
            _resolvers.Clear();
            _registeredMainAssemblyPaths.Clear();
        }

        public void RegisterMainAssemblyPath(string modMainAssemblyPath)
        {
            if (string.IsNullOrWhiteSpace(modMainAssemblyPath))
            {
                throw new ArgumentException("Mod main assembly path is required.", nameof(modMainAssemblyPath));
            }

            var fullPath = System.IO.Path.GetFullPath(modMainAssemblyPath);
            if (_registeredMainAssemblyPaths.Add(fullPath))
            {
                _resolvers.Add(new AssemblyDependencyResolver(fullPath));
            }
        }

        public Assembly LoadMainAssembly(string modMainAssemblyPath)
        {
            return LoadManagedAssemblyFromPath(modMainAssemblyPath);
        }

        protected override Assembly Load(AssemblyName assemblyName)
        {
            if (TryLoadProcessSharedAssembly(assemblyName, out var processShared))
            {
                return processShared;
            }

            bool isHostSharedAssembly = IsHostSharedAssembly(assemblyName.Name);

            var alreadyLoaded = Assemblies.FirstOrDefault(a =>
                string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.Ordinal));
            if (alreadyLoaded != null)
            {
                return alreadyLoaded;
            }

            if (isHostSharedAssembly &&
                TryFindHostAssembly(assemblyName, requireReferenceMatch: false, out var hostShared))
            {
                return hostShared;
            }

            var shared = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a =>
                string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.Ordinal));

            if (shared != null)
            {
                return shared;
            }

            if (isHostSharedAssembly &&
                TryLoadDefaultAssembly(assemblyName, out var defaultAssembly))
            {
                return defaultAssembly;
            }

            if (!isHostSharedAssembly &&
                TryFindHostAssembly(assemblyName, requireReferenceMatch: false, out var hostAssembly))
            {
                return hostAssembly;
            }

            var sharedModAssembly = _sharedAssemblyResolver?.Invoke(assemblyName);
            if (sharedModAssembly != null)
            {
                return sharedModAssembly;
            }

            for (int i = 0; i < _resolvers.Count; i++)
            {
                var path = _resolvers[i].ResolveAssemblyToPath(assemblyName);
                if (path != null)
                {
                    return LoadManagedAssemblyFromPath(path);
                }
            }

            return null;
        }

        private bool TryLoadProcessSharedAssembly(AssemblyName assemblyName, out Assembly assembly)
        {
            assembly = null;
            if (string.IsNullOrWhiteSpace(assemblyName.Name) ||
                !_processSharedAssemblyNames.Contains(assemblyName.Name))
            {
                return false;
            }

            bool isHostSharedAssembly = IsHostSharedAssembly(assemblyName.Name);
            if (isHostSharedAssembly &&
                TryFindHostAssembly(assemblyName, requireReferenceMatch: false, out assembly))
            {
                return true;
            }

            assembly = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(candidate =>
                AssemblyName.ReferenceMatchesDefinition(assemblyName, candidate.GetName()));
            if (assembly != null)
            {
                return true;
            }

            if (!isHostSharedAssembly &&
                TryFindHostAssembly(assemblyName, requireReferenceMatch: true, out assembly))
            {
                return true;
            }

            var sharedModAssembly = _sharedAssemblyResolver?.Invoke(assemblyName);
            if (sharedModAssembly != null)
            {
                assembly = sharedModAssembly;
                return true;
            }

            for (int i = 0; i < _resolvers.Count; i++)
            {
                var path = _resolvers[i].ResolveAssemblyToPath(assemblyName);
                if (path != null)
                {
                    assembly = LoadProcessAssemblyFromPath(path);
                    return true;
                }
            }

            return false;
        }

        private static bool IsHostSharedAssembly(string? assemblyName)
        {
            return !string.IsNullOrWhiteSpace(assemblyName) &&
                (assemblyName.StartsWith("Ludots.", StringComparison.Ordinal) ||
                 string.Equals(assemblyName, "Arch", StringComparison.Ordinal) ||
                 string.Equals(assemblyName, "Arch.System", StringComparison.Ordinal));
        }

        private static bool TryFindHostAssembly(
            AssemblyName assemblyName,
            bool requireReferenceMatch,
            out Assembly assembly)
        {
            var hostAlc = AssemblyLoadContext.GetLoadContext(typeof(ModLoadContext).Assembly);
            if (hostAlc == null || hostAlc == AssemblyLoadContext.Default)
            {
                assembly = null!;
                return false;
            }

            assembly = hostAlc.Assemblies.FirstOrDefault(candidate =>
                AssemblyMatches(assemblyName, candidate.GetName(), requireReferenceMatch));
            return assembly != null;
        }

        private static bool AssemblyMatches(
            AssemblyName requested,
            AssemblyName candidate,
            bool requireReferenceMatch)
        {
            return requireReferenceMatch
                ? AssemblyName.ReferenceMatchesDefinition(requested, candidate)
                : string.Equals(candidate.Name, requested.Name, StringComparison.Ordinal);
        }

        private static bool TryLoadDefaultAssembly(AssemblyName assemblyName, out Assembly assembly)
        {
            try
            {
                assembly = AssemblyLoadContext.Default.LoadFromAssemblyName(assemblyName);
                return assembly != null;
            }
            catch (FileNotFoundException)
            {
            }
            catch (FileLoadException)
            {
            }

            assembly = null!;
            return false;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            for (int i = 0; i < _resolvers.Count; i++)
            {
                var path = _resolvers[i].ResolveUnmanagedDllToPath(unmanagedDllName);
                if (path != null)
                {
                    return LoadUnmanagedDllFromPath(path);
                }
            }

            return IntPtr.Zero;
        }

        private Assembly LoadManagedAssemblyFromPath(string assemblyPath)
        {
            if (string.IsNullOrWhiteSpace(assemblyPath))
            {
                throw new ArgumentException("Assembly path is required.", nameof(assemblyPath));
            }

            var fullPath = Path.GetFullPath(assemblyPath);
            if (_managedAssembliesByPath.TryGetValue(fullPath, out var loadedAssembly))
            {
                return loadedAssembly;
            }

            loadedAssembly = RequiresProcessAssemblyLoad(fullPath)
                ? LoadProcessAssemblyFromPath(fullPath)
                : LoadManagedAssemblyFromStream(fullPath);

            _managedAssembliesByPath[fullPath] = loadedAssembly;
            return loadedAssembly;
        }

        private Assembly LoadManagedAssemblyFromStream(string fullPath)
        {
            using var assemblyStream = OpenReadStream(fullPath);
            using var pdbStream = TryOpenSymbolStream(fullPath);
            return pdbStream != null
                ? LoadFromStream(assemblyStream, pdbStream)
                : LoadFromStream(assemblyStream);
        }

        private static Assembly LoadProcessAssemblyFromPath(string fullPath)
        {
            AssemblyName assemblyName = AssemblyName.GetAssemblyName(fullPath);
            var loadedAssembly = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(assembly =>
                AssemblyName.ReferenceMatchesDefinition(assemblyName, assembly.GetName()));
            return loadedAssembly ?? AssemblyLoadContext.Default.LoadFromAssemblyPath(fullPath);
        }

        private bool RequiresProcessAssemblyLoad(string fullPath)
        {
            string assemblyName = Path.GetFileNameWithoutExtension(fullPath);
            return _processSharedAssemblyNames.Contains(assemblyName);
        }

        private static FileStream OpenReadStream(string fullPath)
        {
            return new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
        }

        private static Stream? TryOpenSymbolStream(string assemblyPath)
        {
            var pdbPath = Path.ChangeExtension(assemblyPath, ".pdb");
            if (!File.Exists(pdbPath))
            {
                return null;
            }

            return OpenReadStream(pdbPath);
        }

        /// <summary>
        /// 卸载 collectible 上下文前切断对 ModLoader 的解析委托与程序集缓存，
        /// 否则 ModLoadContext → ModLoader → EngineSystemRegistrar → GameEngine 的环会阻止 ALC 回收。
        /// </summary>
        internal void ReleaseUnloadReferences()
        {
            _sharedAssemblyResolver = null;
            _managedAssembliesByPath.Clear();
            _resolvers.Clear();
            _registeredMainAssemblyPaths.Clear();
        }
    }

}
