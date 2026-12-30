using System;
using System.Collections.Generic;

namespace ModTek.Common;

// Lightweight callback bridge from ModTek into ModTek.Preloader without adding a direct assembly reference.
internal static class PreloaderBridge
{
    internal static Action<IReadOnlyList<string>> PrewarmAssemblyShims;
}
