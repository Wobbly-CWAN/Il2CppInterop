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

    /// <summary>
    ///     Returns the managed wrapper for an IL2CPP object. The wrapper's type is the object's runtime class (the
    ///     most derived class that has a generated type), as long as that is a <typeparamref name="T" />, so type
    ///     checks, casts and <c>GetType()</c> behave as they would on Mono. Each object has one pooled wrapper while
    ///     that wrapper is alive, so reference equality and dictionary keys work as well.
    /// </summary>
    public static T Get<T>(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return default;

        var ownClass = IL2CPP.il2cpp_object_get_class(ptr);
        if (RuntimeSpecificsStore.IsInjected(ownClass))
        {
            var monoObject = ClassInjectorBase.GetMonoObjectFromIl2CppPointer(ptr);
            if (monoObject is T monoObjectT) return monoObjectT;
        }

        if (DisableCaching) return Create<T>(ptr, ownClass, out _);

        if (s_cache.TryGetValue(ptr, out var reference) && reference.TryGetTarget(out var cachedObject))
        {
            if (cachedObject is T cachedObjectT) return cachedObjectT;

            // Interfaces are generated as classes, so the class's own wrapper can't be one. Hand out a separate
            // wrapper and keep the pooled one.
            if (DeclaredType<T>.IsInterface) return Il2CppObjectBase.InitializerStore<T>.Initializer(ptr);

            // T is more specific than the type the pool knew for this object: replace it.
            cachedObject.pooledPtr = IntPtr.Zero;
        }

        var newObj = Create<T>(ptr, ownClass, out var poolable);
        if (!poolable) return newObj;

        var il2CppObjectBase = Unsafe.As<T, Il2CppObjectBase>(ref newObj);
        // Its constructor may have pooled it already (see Register).
        if (il2CppObjectBase.pooledPtr == ptr && il2CppObjectBase.pooledReference != null) return newObj;

        var newReference = new WeakReference<Il2CppObjectBase>(il2CppObjectBase);
        s_cache[ptr] = newReference;
        il2CppObjectBase.pooledPtr = ptr;
        il2CppObjectBase.pooledReference = newReference;
        return newObj;
    }

    /// <summary>
    ///     Pools a wrapper made by a constructor, such as <c>new GameObject()</c>, so that fetching the same object
    ///     later returns this wrapper instead of a second one. Only a wrapper of the object's runtime class is pooled,
    ///     and never in place of a live pooled wrapper.
    /// </summary>
    internal static void Register(Il2CppObjectBase obj, IntPtr ptr)
    {
        if (DisableCaching || ptr == IntPtr.Zero) return;

        var ownClass = IL2CPP.il2cpp_object_get_class(ptr);
        if (RuntimeSpecificsStore.IsInjected(ownClass)) return;

        var wrapper = Il2CppRuntimeTypes.WrapperFor(ownClass);
        if (wrapper == null || wrapper.Type != obj.GetType()) return;

        var newReference = new WeakReference<Il2CppObjectBase>(obj);
        while (true)
        {
            if (s_cache.TryGetValue(ptr, out var existing))
            {
                if (existing.TryGetTarget(out _)) return;
                if (s_cache.TryUpdate(ptr, newReference, existing)) break;
            }
            else if (s_cache.TryAdd(ptr, newReference))
            {
                break;
            }
        }

        obj.pooledPtr = ptr;
        obj.pooledReference = newReference;
    }

    private static T Create<T>(IntPtr ptr, IntPtr ownClass, out bool poolable)
    {
        var wrapper = Il2CppRuntimeTypes.WrapperFor(ownClass);
        if (wrapper != null && typeof(T).IsAssignableFrom(wrapper.Type))
        {
            poolable = true;
            return (T)(object)wrapper.Create(ptr);
        }

        // No generated type for the runtime class is a T: an interface, or a type the runtime class lookup
        // couldn't resolve. Fall back to the declared type, and pool it unless it's an interface.
        poolable = !DeclaredType<T>.IsInterface;
        return Il2CppObjectBase.InitializerStore<T>.Initializer(ptr);
    }

    private static class DeclaredType<T>
    {
        public static readonly bool IsInterface = ComputeIsInterface();

        private static bool ComputeIsInterface()
        {
            try
            {
                var classPointer = Il2CppClassPointerStore<T>.NativeClassPtr;
                return classPointer != IntPtr.Zero && IL2CPP.il2cpp_class_is_interface(classPointer);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
