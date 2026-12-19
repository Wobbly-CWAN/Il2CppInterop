using System;

namespace Il2CppInterop.Runtime.InteropTypes.Fields;

internal static unsafe class FieldWriteBarrier
{
    private static bool ourNoBarrier;

    /// <summary>
    ///     Stores a reference into a field of an IL2CPP object through the GC's write barrier, so an incremental
    ///     collection that has already marked <paramref name="obj" /> still sees the new reference. Runtimes that don't
    ///     export il2cpp_gc_wbarrier_set_field get a plain store.
    /// </summary>
    public static void Write(IntPtr obj, IntPtr* field, IntPtr value)
    {
        if (!ourNoBarrier)
        {
            try
            {
                IL2CPP.il2cpp_gc_wbarrier_set_field(obj, (IntPtr)field, value);
                return;
            }
            catch (EntryPointNotFoundException)
            {
                ourNoBarrier = true;
            }
        }

        *field = value;
    }
}
