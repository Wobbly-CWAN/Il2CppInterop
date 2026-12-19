using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Il2CppInterop.Runtime.InteropTypes;
using Object = Il2CppSystem.Object;

namespace Il2CppInterop.Runtime.Runtime;

public static class Il2CppObjectPool
{
    internal static bool DisableCaching { get; set; }

    private static readonly ConcurrentDictionary<IntPtr, WeakReference<Il2CppObjectBase>> s_cache = new();

    internal static void Remove(IntPtr ptr, WeakReference<Il2CppObjectBase> reference)
    {
        // Only remove the entry if it is still ours. By the time a wrapper's finalizer runs, Get<T> may have
        // replaced its dead entry with a newer wrapper for the same pointer; removing that one would make the
        // next Get<T> create a third wrapper while the second is still alive.
        s_cache.TryRemove(new KeyValuePair<IntPtr, WeakReference<Il2CppObjectBase>>(ptr, reference));
    }

    public static T Get<T>(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return default;

        var ownClass = IL2CPP.il2cpp_object_get_class(ptr);
        if (RuntimeSpecificsStore.IsInjected(ownClass))
        {
            var monoObject = ClassInjectorBase.GetMonoObjectFromIl2CppPointer(ptr);
            if (monoObject is T monoObjectT) return monoObjectT;
        }

        if (DisableCaching) return Il2CppObjectBase.InitializerStore<T>.Initializer(ptr);

        if (s_cache.TryGetValue(ptr, out var reference) && reference.TryGetTarget(out var cachedObject))
        {
            if (cachedObject is T cachedObjectT) return cachedObjectT;
            cachedObject.pooledPtr = IntPtr.Zero;
            // This leaves the case when you cast to an interface handled as if nothing was cached
        }

        var newObj = Il2CppObjectBase.InitializerStore<T>.Initializer(ptr);

        var il2CppObjectBase = Unsafe.As<T, Il2CppObjectBase>(ref newObj);
        var newReference = new WeakReference<Il2CppObjectBase>(il2CppObjectBase);
        s_cache[ptr] = newReference;
        il2CppObjectBase.pooledPtr = ptr;
        il2CppObjectBase.pooledReference = newReference;
        return newObj;
    }
}
