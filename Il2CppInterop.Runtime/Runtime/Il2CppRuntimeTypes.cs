using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.InteropTypes;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Runtime;

/// <summary>
///     Maps IL2CPP classes to the interop types generated for them, so that objects can be wrapped as their runtime
///     class instead of the type a signature declares.
/// </summary>
internal static unsafe class Il2CppRuntimeTypes
{
    // Mirrors GeneratorOptions.NamespacesAndAssembliesToPrefix (the default opt-in prefix mode). Names are only
    // candidates: every match is checked against the class pointer, so a generator run with other options still
    // resolves through the unprefixed or prefixed alternative.
    private static readonly string[] s_prefixedNames = { "System", "mscorlib", "Microsoft", "Mono", "I18N" };
    private const string Il2CppPrefix = "Il2Cpp";

    private static readonly ConcurrentDictionary<IntPtr, Type?> s_exactTypes = new();
    private static readonly ConcurrentDictionary<IntPtr, WrapperType?> s_wrapperTypes = new();
    private static readonly ConcurrentDictionary<string, Assembly?> s_assemblies = new();

    // Checking a candidate runs its static constructor, which can create wrappers and so come back here. A class
    // asked for again while it is being resolved on this thread gets null, and no answer computed meanwhile is cached.
    [ThreadStatic] private static HashSet<IntPtr>? t_resolving;
    [ThreadStatic] private static int t_reentered;

    internal sealed class WrapperType
    {
        public readonly Type Type;
        public readonly Func<IntPtr, Il2CppObjectBase> Create;

        public WrapperType(Type type, Func<IntPtr, Il2CppObjectBase> create)
        {
            Type = type;
            Create = create;
        }
    }

    static Il2CppRuntimeTypes()
    {
        AppDomain.CurrentDomain.AssemblyLoad += (_, args) =>
        {
            // A name that failed to resolve earlier may resolve now.
            var name = args.LoadedAssembly.GetName().Name;
            if (name != null && s_assemblies.TryGetValue(name, out var known) && known == null)
                s_assemblies.TryRemove(name, out Assembly? _);
        };
    }

    /// <summary>
    ///     The wrapper type for objects of the given class: the generated type of the most derived class in its
    ///     hierarchy that has one. Injected classes and value types are skipped, so a boxed struct is wrapped as its
    ///     reference-type base. Null if nothing was found (not even Il2CppSystem.Object).
    /// </summary>
    internal static WrapperType? WrapperFor(IntPtr klass)
    {
        if (klass == IntPtr.Zero) return null;
        if (s_wrapperTypes.TryGetValue(klass, out var known)) return known;

        var reentered = t_reentered;
        WrapperType? result = null;
        try
        {
            for (var current = klass; current != IntPtr.Zero; current = IL2CPP.il2cpp_class_get_parent(current))
            {
                if (current != klass && s_wrapperTypes.TryGetValue(current, out var inherited))
                {
                    result = inherited;
                    break;
                }

                if (RuntimeSpecificsStore.IsInjected(current) || IL2CPP.il2cpp_class_is_valuetype(current)) continue;

                var type = ExactType(current);
                if (type == null || type.IsValueType || !typeof(Il2CppObjectBase).IsAssignableFrom(type)) continue;

                result = new WrapperType(type, MakeInitializer(type));
                break;
            }
        }
        catch (Exception ex)
        {
            Logger.Instance.LogWarning("Couldn't find the runtime type for IL2CPP class {ClassName}: {Error}",
                IL2CPP.il2cpp_class_get_name_(klass), ex.Message);
            result = null;
        }

        if (result != null && result.Type != ExactTypeIfKnown(klass))
            Logger.Instance.LogTrace("Objects of IL2CPP class {ClassName} are wrapped as {Type}",
                IL2CPP.il2cpp_class_get_name_(klass), result.Type);

        if (t_reentered != reentered) return result;
        return s_wrapperTypes.GetOrAdd(klass, result);
    }

    private static Type? ExactTypeIfKnown(IntPtr klass) => s_exactTypes.TryGetValue(klass, out var type) ? type : null;

    private static Func<IntPtr, Il2CppObjectBase> MakeInitializer(Type type)
    {
        var store = typeof(Il2CppObjectBase.InitializerStore<>).MakeGenericType(type);
        var initializer = store.GetProperty(nameof(Il2CppObjectBase.InitializerStore<object>.Initializer),
            BindingFlags.Public | BindingFlags.Static)!.GetValue(null);
        // Func<IntPtr, TDerived> converts to Func<IntPtr, Il2CppObjectBase>: TResult is covariant.
        return (Func<IntPtr, Il2CppObjectBase>)initializer!;
    }

    /// <summary>
    ///     The interop type generated for exactly this class (closed over its type arguments for generic classes),
    ///     or null. A candidate is accepted only if its class pointer is this class.
    /// </summary>
    internal static Type? ExactType(IntPtr klass)
    {
        if (klass == IntPtr.Zero) return null;
        if (s_exactTypes.TryGetValue(klass, out var known)) return known;

        t_resolving ??= new HashSet<IntPtr>();
        if (!t_resolving.Add(klass))
        {
            t_reentered++;
            return null;
        }

        var reentered = t_reentered;
        Type? result;
        try
        {
            result = FindExactType(klass);
        }
        catch (Exception ex)
        {
            Logger.Instance.LogTrace("No interop type for IL2CPP class {ClassName}: {Error}",
                IL2CPP.il2cpp_class_get_name_(klass), ex.Message);
            result = null;
        }
        finally
        {
            t_resolving.Remove(klass);
        }

        if (t_reentered != reentered) return result;
        return s_exactTypes.GetOrAdd(klass, result);
    }

    private static Type? FindExactType(IntPtr klass)
    {
        var names = new List<string>();
        var outermost = klass;
        for (var current = klass; current != IntPtr.Zero; current = IL2CPP.il2cpp_class_get_declaring_type(current))
        {
            names.Insert(0, MakeValidInSource(IL2CPP.il2cpp_class_get_name_(current) ?? ""));
            outermost = current;
        }

        var nestedName = string.Join("+", names);
        var namespaceName = IL2CPP.il2cpp_class_get_namespace_(outermost) ?? "";
        var assemblyName = IL2CPP.il2cpp_class_get_assemblyname_(klass);
        if (string.IsNullOrEmpty(assemblyName))
        {
            assemblyName = IL2CPP.il2cpp_image_get_name_(IL2CPP.il2cpp_class_get_image(klass)) ?? "";
            if (assemblyName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                assemblyName = assemblyName.Substring(0, assemblyName.Length - 4);
        }

        Type[]? genericArguments = null;
        var genericArgumentsRead = false;

        foreach (var candidateAssembly in Candidates(assemblyName))
        {
            var assembly = FindInteropAssembly(candidateAssembly);
            if (assembly == null) continue;

            foreach (var candidateNamespace in Candidates(namespaceName))
            {
                var definition = assembly.GetType(
                    candidateNamespace.Length > 0 ? candidateNamespace + "." + nestedName : nestedName, false);
                if (definition == null) continue;

                var type = definition;
                if (definition.IsGenericTypeDefinition)
                {
                    if (!genericArgumentsRead)
                    {
                        genericArguments = GenericArguments(klass);
                        genericArgumentsRead = true;
                    }

                    if (genericArguments == null ||
                        genericArguments.Length != definition.GetGenericArguments().Length) continue;

                    try
                    {
                        type = definition.MakeGenericType(genericArguments);
                    }
                    catch (ArgumentException)
                    {
                        continue;
                    }
                }

                if (Il2CppClassPointerStore.GetNativeClassPointer(type) == klass) return type;
            }
        }

        return null;
    }

    private static Type[]? GenericArguments(IntPtr klass)
    {
        var typePointer = (Il2CppTypeStruct*)IL2CPP.il2cpp_class_get_type(klass);
        if (typePointer == null) return null;

        var type = UnityVersionHandler.Wrap(typePointer);
        if (type.Type != Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST) return null;

        var genericClass = (Il2CppGenericClass*)type.Data;
        var instance = genericClass->context.class_inst;
        if (instance == null) return null;

        var arguments = new Type?[instance->type_argc];
        for (var i = 0; i < arguments.Length; i++)
        {
            arguments[i] = GenericArgument(instance->type_argv[i]);
            if (arguments[i] == null) return null;
        }

        return arguments!;
    }

    // The type the generated code uses for a generic argument: primitives and string stay System types.
    private static Type? GenericArgument(Il2CppTypeStruct* typePointer)
    {
        var type = UnityVersionHandler.Wrap(typePointer);
        if (type.ByRef) return null;

        switch (type.Type)
        {
            case Il2CppTypeEnum.IL2CPP_TYPE_BOOLEAN: return typeof(bool);
            case Il2CppTypeEnum.IL2CPP_TYPE_CHAR: return typeof(char);
            case Il2CppTypeEnum.IL2CPP_TYPE_I1: return typeof(sbyte);
            case Il2CppTypeEnum.IL2CPP_TYPE_U1: return typeof(byte);
            case Il2CppTypeEnum.IL2CPP_TYPE_I2: return typeof(short);
            case Il2CppTypeEnum.IL2CPP_TYPE_U2: return typeof(ushort);
            case Il2CppTypeEnum.IL2CPP_TYPE_I4: return typeof(int);
            case Il2CppTypeEnum.IL2CPP_TYPE_U4: return typeof(uint);
            case Il2CppTypeEnum.IL2CPP_TYPE_I8: return typeof(long);
            case Il2CppTypeEnum.IL2CPP_TYPE_U8: return typeof(ulong);
            case Il2CppTypeEnum.IL2CPP_TYPE_R4: return typeof(float);
            case Il2CppTypeEnum.IL2CPP_TYPE_R8: return typeof(double);
            case Il2CppTypeEnum.IL2CPP_TYPE_I: return typeof(IntPtr);
            case Il2CppTypeEnum.IL2CPP_TYPE_U: return typeof(UIntPtr);
            case Il2CppTypeEnum.IL2CPP_TYPE_STRING: return typeof(string);
            case Il2CppTypeEnum.IL2CPP_TYPE_OBJECT: return typeof(Il2CppSystem.Object);
            case Il2CppTypeEnum.IL2CPP_TYPE_CLASS:
            case Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE:
            case Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST:
                return ExactType(IL2CPP.il2cpp_class_from_type((IntPtr)typePointer));
            default:
                // Arrays, pointers and generic parameters: let the caller fall back to a base class.
                return null;
        }
    }

    private static IEnumerable<string> Candidates(string name)
    {
        if (name.Length == 0)
        {
            yield return name;
            yield break;
        }

        var prefixed = Il2CppPrefix + name;
        if (s_prefixedNames.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
        {
            yield return prefixed;
            yield return name;
        }
        else
        {
            yield return name;
            yield return prefixed;
        }
    }

    // Only generated assemblies: a plain "System" must not resolve to the runtime's own System.dll.
    private static Assembly? FindInteropAssembly(string name)
    {
        if (s_assemblies.TryGetValue(name, out var known)) return known;

        Assembly? found = null;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetName().Name != name) continue;
            found = assembly;
            break;
        }

        if (found == null)
        {
            try
            {
                found = Assembly.Load(new AssemblyName(name));
            }
            catch (Exception)
            {
                found = null;
            }
        }

        if (found != null && !IsInteropAssembly(found)) found = null;
        return s_assemblies.GetOrAdd(name, found);
    }

    private static bool IsInteropAssembly(Assembly assembly)
    {
        var runtimeName = typeof(Il2CppObjectBase).Assembly.GetName().Name;
        return assembly != typeof(Il2CppObjectBase).Assembly &&
               assembly.GetReferencedAssemblies().Any(reference => reference.Name == runtimeName);
    }

    // The generator's StringEx.MakeValidInSource: characters invalid in C# names become '_', and a leading digit
    // gets a '_' prefix.
    private static string MakeValidInSource(string name)
    {
        if (name.Length == 0) return name;

        char[]? chars = null;
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsDigit(c) || c is >= 'a' and <= 'z' || c is >= 'A' and <= 'Z' || c == '_' || c == '`') continue;
            chars ??= name.ToCharArray();
            chars[i] = '_';
        }

        var result = chars == null ? name : new string(chars);
        return char.IsDigit(result[0]) ? "_" + result : result;
    }
}
