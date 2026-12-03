using KSerialization;

namespace LiveDevTest
{
    /// <summary>
    /// A pinned type for the guard demo. It is a serializable KMonoBehaviour and is
    /// never attached to anything. Its only job is to be the type the demo changes, which the
    /// oni-dev guard must REFUSE with "restart ONI to apply" and nothing loaded:
    ///   FIELD      its serialized field changes int -> float (shape change, rule 2)
    ///   PROBEBODY  a method body changes (Mode A refuses body-only changes on serializable types)
    ///   NEWPINNED  a second serializable component appears (rule 1)
    /// </summary>
    [SerializationConfig(MemberSerialization.OptIn)]
    public class LiveDevProbe : KMonoBehaviour
    {
#if LIVEDEV_VARIANT_FIELD
        [Serialize]
        public float probeValue;
#else
        [Serialize]
        public int probeValue;
#endif

#if LIVEDEV_VARIANT_PROBEBODY
        public int Doubled() => (int)probeValue * 3;
#else
        public int Doubled() => (int)probeValue * 2;
#endif

        // Access-check targets. All internal: a reloaded copy is another
        // assembly, so every use of these from Helper is a cross-assembly internal access once the
        // CLI has renamed the copy.
        internal int internalValue = 7;
        internal static int internalStatic = 7;
        internal static int InternalMethod() => 7;
    }

    /// <summary>The common "internal component" shape, for the access check.</summary>
    [SerializationConfig(MemberSerialization.OptIn)]
    internal sealed class LiveDevInternalProbe : KMonoBehaviour
    {
        [Serialize]
        internal int hidden = 7;
    }

#if LIVEDEV_VARIANT_NEWPINNED
    [SerializationConfig(MemberSerialization.OptIn)]
    public class LiveDevProbe2 : KMonoBehaviour
    {
        [Serialize]
        public int other;
    }
#endif
}
