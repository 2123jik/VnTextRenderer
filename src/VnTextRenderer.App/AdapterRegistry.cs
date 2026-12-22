using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using VnTextRenderer.Core;

namespace VnTextRenderer.App;

public static class AdapterRegistry
{
    private sealed class AdapterLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        public AdapterLoadContext(string pluginPath) : base(isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(pluginPath);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name == typeof(IGameAdapter).Assembly.GetName().Name)
                return null;

            string? path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path != null ? LoadFromAssemblyPath(path) : null;
        }
    }

    public static List<IGameAdapter> LoadAll() => LoadAll(out _);

    public static List<IGameAdapter> LoadAll(out List<string> errors)
    {
        var adapters = new List<IGameAdapter>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        errors = new List<string>();

        var candidateDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(AppContext.BaseDirectory, "adapters"),
            Path.Combine(Directory.GetCurrentDirectory(), "adapters"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\adapters"))
        };

        var targetDlls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in candidateDirs)
        {
            if (!Directory.Exists(dir)) continue;

            foreach (string dll in Directory.EnumerateFiles(dir, "*Adapter*.dll", SearchOption.AllDirectories))            {
                targetDlls.Add(Path.GetFullPath(dll));
            }
        }

        // 最新编译的优先，避免旧目录残留 DLL 顶掉新 DLL
        foreach (string dllPath in targetDlls.OrderByDescending(File.GetLastWriteTimeUtc))
        {
            try
            {
                var context = new AdapterLoadContext(dllPath);
                Assembly asm = context.LoadFromAssemblyPath(dllPath);

                foreach (Type type in asm.GetExportedTypes())
                {
                    if (type.IsAbstract || !typeof(IGameAdapter).IsAssignableFrom(type))
                        continue;

                    if (type.GetConstructor(Type.EmptyTypes) == null)
                        continue;

                    if (Activator.CreateInstance(type) is IGameAdapter instance)
                    {
                        if (seenIds.Add(instance.Id))
                            adapters.Add(instance);
                        else
                            instance.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                string msg = $"加载适配器失败: {Path.GetFileName(dllPath)} -> {ex.Message}";
                errors.Add(msg);
                Debug.WriteLine(msg);
            }
        }

        return adapters;
    }
}