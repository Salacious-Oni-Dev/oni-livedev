namespace LiveDevTest
{
    /// <summary>
    /// The plain methods the demo changes live. Both are tiny on purpose: they are exactly the
    /// shape a JIT inlines, so a reload that shows the new value proves either that Mono did not
    /// inline them into the postfix, or that re-patching made the inlining irrelevant.
    /// </summary>
    public static class Helper
    {
        /// <summary>The demo edits this string: "v1" -> "v2" -> ...</summary>
#if LIVEDEV_VARIANT_BODY
        public static string Marker() => "v2";
#else
        public static string Marker() => "v1";
#endif

        /// <summary>The inlining probe: a one-line arithmetic body the demo edits (+1 -> +2).</summary>
#if LIVEDEV_VARIANT_BODY
        public static int Compute(int x) => x + 2;
#else
        public static int Compute(int x) => x + 1;
#endif

        /// <summary>
        /// The live evidence that pinning works: this names the assembly that DEFINES
        /// LiveDevProbe. In a reloaded copy it must still print the boot assembly ("LiveDevTest"),
        /// never the copy ("LiveDevTest-ldN"), because the CLI retargets the pinned type to the boot
        /// assembly and deletes the copy's own definition of it.
        /// </summary>
        public static string ProbeAssembly() => typeof(LiveDevProbe).Assembly.GetName().Name;

        /// <summary>
        /// The access check. Each line JITs a cross-assembly INTERNAL access from
        /// a reloaded copy into the boot assembly: an instance field (the ldfld is compiled even
        /// when the probe is null at runtime), a static field, a method call and an internal pinned
        /// type. A Mono access check fails this method at JIT time, so the CALLER catches it
        /// (<see cref="AccessCheck"/>) and the tick line says which exception it was.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static string AccessBody()
        {
            LiveDevProbe probe = Game.Instance != null ? Game.Instance.GetComponent<LiveDevProbe>() : null;
            int field = probe != null ? probe.internalValue : 7;
            LiveDevInternalProbe ip = Game.Instance != null ? Game.Instance.GetComponent<LiveDevInternalProbe>() : null;
            int hidden = ip != null ? ip.hidden : 7;
#if LIVEDEV_VARIANT_ACCESSFAULT
            if (field + hidden > 0)
                throw new System.FieldAccessException("planted fault (ACCESSFAULT variant)");
#endif
            return $"{field}{LiveDevProbe.internalStatic}{LiveDevProbe.InternalMethod()}{hidden}:{typeof(LiveDevInternalProbe).Assembly.GetName().Name}";
        }

        public static string AccessCheck()
        {
            try { return "ok:" + AccessBody(); }
            catch (System.Exception e) { return "FAIL:" + e.GetType().Name; }
        }

        private static bool spawnedB;

        /// <summary>Creates the one live <see cref="LiveDevB"/> (the Mode B fixture) once a game is up.
        /// The flag is a static of this NON-pinned type, so reloads carry it and never spawn twice.</summary>
        public static void EnsureB()
        {
            if (spawnedB || Game.Instance == null)
                return;
            spawnedB = true;
            var go = new UnityEngine.GameObject("LiveDevB");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<LiveDevB>();
        }
    }
}
