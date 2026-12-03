using UnityEngine;

namespace LiveDevTest
{
    /// <summary>
    /// The Mode B fixture. A live component: one instance
    /// is created from the patch (<see cref="Helper.EnsureB"/>) on its own GameObject, so it is a
    /// BOOT-type object that no reload can replace, and nothing about it is saved. Its methods only
    /// change in the running game if the host redirects the boot methods to the new bodies.
    ///
    /// Once a second it logs one line the demo reads:
    ///   [LiveDevTest] btick bmark=b0 secret=5 lam=101 fin=11 getter=3 hoist=- asm=...
    ///     bmark   the Update body itself (marker changed, then reverted)
    ///     secret  a PRIVATE field read by the redirected body 
    ///     lam     a lambda cached in a field by Awake; its body lives in the nested
    ///             compiler-generated &lt;&gt;c class (x + 100 -> x + 200)
    ///     fin     a try/finally method (+= 10 -> += 20)
    ///     getter  a one-line getter called from an UNCHANGED boot method (the inlining case)
    ///     hoist   a NEW private method on this live type (hoisted to the copy; it reads `secret`,
    ///             a cross-assembly private access from the copy)
    ///
    /// Self-test fixtures (`oni-dev selftest`, -p:LiveDevVariant=X):
    ///   BUPDATE    Update's marker changes                       redirect, pinned
    ///   BLAMBDA    the lambda body x + 100 -> x + 200             redirect in &lt;&gt;c
    ///   BFINALLY   the finally block += 10 -> += 20               redirect with an exception block
    ///   BGETTER    Tiny 3 -> 4                                    redirect of a getter
    ///   BHOIST     Update calls a new private Hoisted()           hoist + redirect
    ///   BGENERIC   Echo&lt;T&gt; body change                           REFUSED (generic)
    ///   BNEWLAMBDA Update gains a second lambda                   REFUSED (new &lt;&gt;c member)
    /// </summary>
    public class LiveDevB : MonoBehaviour
    {
        private int secret = 5;
        private float last = -1f;

        private System.Func<int, int> lam;

        /// <summary>The lambda is built here, not in a field initializer. Roslyn names a lambda
        /// after its enclosing method's ordinal, and a field initializer's enclosing method is the
        /// implicit constructor, whose ordinal comes after every declared member: adding ANY method
        /// (the Hoisted case) would rename it and get refused (selftest BHOIST). Awake is
        /// declared before anything the arms add, so its lambda keeps its name.</summary>
        private void Awake()
        {
#if LIVEDEV_VARIANT_BLAMBDA
            lam = x => x + 200;
#else
            lam = x => x + 100;
#endif
        }

        private void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (now - last < 1f)
                return;
            last = now;
#if LIVEDEV_VARIANT_BUPDATE
            string bmark = "b1";
#else
            string bmark = "b0";
#endif
#if LIVEDEV_VARIANT_BHOIST
            string hoist = Hoisted().ToString();
#else
            string hoist = "-";
#endif
#if LIVEDEV_VARIANT_BNEWLAMBDA
            System.Func<int> extra = () => secret + 1;
            hoist = extra().ToString();
#endif
            Debug.Log($"[LiveDevTest] btick bmark={bmark} secret={secret} lam={lam(1)} fin={Finally()} getter={GetterCaller()} " +
                      $"hoist={hoist} echo={Echo(7)} asm={typeof(LiveDevB).Assembly.GetName().Name}");
        }

        private int Finally()
        {
            int r = 0;
            try
            {
                r = 1;
            }
            finally
            {
#if LIVEDEV_VARIANT_BFINALLY
                r += 20;
#else
                r += 10;
#endif
            }
            return r;
        }

#if LIVEDEV_VARIANT_BGETTER
        public int Tiny => 4;
#else
        public int Tiny => 3;
#endif

        /// <summary>Never edited: the boot caller of <see cref="Tiny"/>. If Mono inlined Tiny into
        /// it before the reload, this caller shows the old value here.</summary>
        private int GetterCaller() => Tiny;

#if LIVEDEV_VARIANT_BGENERIC
        private T Echo<T>(T v) { T w = v; return w; }
#else
        private T Echo<T>(T v) => v;
#endif

#if LIVEDEV_VARIANT_BHOIST
        private int Hoisted() => secret * 2;
#endif
    }
}
