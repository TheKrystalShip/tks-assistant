namespace TheKrystalShip.Llm.Backends;

/// <summary>
/// Hands back the memory a picture's bytes took once they are written. A picture is read, encoded and
/// written into a request whole, each a buffer of megabytes that is garbage as soon as the request is
/// sent; the collector, sized to the process's memory limit, would let those gather until it neared
/// the limit, and the service's limit throttles the process well before that. So whatever handled
/// them says so, and the heap is collected and returned to the system then.
/// </summary>
public static class LargeBuffers
{
    public static void Release() =>
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
}
