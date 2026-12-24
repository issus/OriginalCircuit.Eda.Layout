namespace OriginalCircuit.Eda.Layout;

/// <summary>Finds the interfaces of a design: its memories, video, USB, Ethernet and the like.</summary>
public static class DesignInterfaces
{
    /// <summary>Finds them by the names of pins, at whichever end has names that tell.</summary>
    /// <param name="intent">What the design's schematics tell.</param>
    /// <param name="library">The interfaces to look for; null for <see cref="InterfaceLibrary.Default"/>.</param>
    /// <param name="told">What is at some parts, by designator, where that is known better: an interface's name, or none.</param>
    /// <returns>The interfaces.</returns>
    public static IReadOnlyList<DesignInterface> Find(DesignIntent intent, InterfaceLibrary? library = null, IReadOnlyDictionary<string, string>? told = null)
    {
        ArgumentNullException.ThrowIfNull(intent);
        return InterfaceFinder.Find(intent, library ?? InterfaceLibrary.Default, told ?? new Dictionary<string, string>());
    }
}
