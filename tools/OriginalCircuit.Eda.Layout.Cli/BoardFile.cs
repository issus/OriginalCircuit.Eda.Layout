using OriginalCircuit.Altium;
using OriginalCircuit.Altium.Connectivity;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout.Cli;

// A board and what only its format can do: be opened, poured and saved. Another format gets a case here and nothing else.
internal sealed class BoardFile
{
    private BoardFile(IPcbDocument board, Action<IReadOnlyList<IPcbZone>> pour, Func<string, Task> save, IReadOnlyList<string> problems) => (Board, Pour, Save, Problems) = (board, pour, save, problems);

    public IPcbDocument Board { get; }
    public Action<IReadOnlyList<IPcbZone>> Pour { get; }
    public Func<string, Task> Save { get; }
    public IReadOnlyList<string> Problems { get; }

    // What a design's schematics tell, from its project.
    public static async Task<DesignIntent> Intent(string project)
    {
        if (!File.Exists(project)) throw new FileNotFoundException($"There is no file {project}");
        if (!Path.GetExtension(project).Equals(".prjpcb", StringComparison.OrdinalIgnoreCase)) throw new UsageException($"{Path.GetExtension(project)} projects cannot be opened: it opens .PrjPcb");
        try
        {
            return DesignIntent.Read(await ProjectNetlistBuilder.BuildAsync(await new PrjPcbReader().ReadAsync(project)));
        }
        catch (AltiumFileException e)
        {
            throw new IOException($"{project} cannot be read: {e.Message}", e);
        }
    }

    public static async Task<BoardFile> Open(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"There is no file {path}");
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".pcbdoc":
                PcbDocument board;
                try
                {
                    board = (PcbDocument)await AltiumLibrary.OpenPcbDocAsync(path);
                }
                catch (AltiumFileException e)
                {
                    throw new IOException($"{path} cannot be read: {e.Message}", e);
                }
                return new BoardFile(board, zones => board.Pour(zones.Cast<PcbPolygon>()), async to => await board.SaveAsync(to), board.Diagnostics.Select(d => $"{d.Severity}: {d.Message}").ToList());
            case var other:
                throw new UsageException($"{other} files cannot be opened: it opens .PcbDoc");
        }
    }
}
