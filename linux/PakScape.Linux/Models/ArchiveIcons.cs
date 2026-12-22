using Avalonia.Media;
using PakStudio.Core.Nodes;
using PakStudio.Core.Preview;

namespace PakScape.Linux.Models;

/// <summary>Outline icons for archive items, drawn with the muted text color.</summary>
public static class ArchiveIcons
{
    public static Geometry Folder { get; } =
        Geometry.Parse("M 1,4 L 1,14 L 19,14 L 19,5 L 9,5 L 7,2 L 1,2 Z");

    public static Geometry Document { get; } =
        Geometry.Parse("M 4,1 L 12,1 L 16,5 L 16,19 L 4,19 Z M 12,1 L 12,5 L 16,5");

    public static Geometry Map { get; } =
        Geometry.Parse("M 1,4 L 7,2 L 13,4 L 19,2 L 19,16 L 13,18 L 7,16 L 1,18 Z M 7,2 L 7,16 M 13,4 L 13,18");

    public static Geometry Model { get; } =
        Geometry.Parse("M 10,1 L 18,5 L 18,15 L 10,19 L 2,15 L 2,5 Z M 2,5 L 10,9 L 18,5 M 10,9 L 10,19");

    public static Geometry Audio { get; } =
        Geometry.Parse("M 2,8 L 6,8 L 11,3 L 11,17 L 6,12 L 2,12 Z M 14,7 C 16,9 16,11 14,13 M 17,4 C 21,8 21,12 17,16");

    public static Geometry Previous { get; } = Geometry.Parse("M 10,2 L 4,8 L 10,14");

    public static Geometry Next { get; } = Geometry.Parse("M 4,2 L 10,8 L 4,14");

    public static Geometry Play { get; } = Geometry.Parse("M 3,1 L 15,8 L 3,15 Z");

    public static Geometry Pause { get; } =
        Geometry.Parse("M 3,1 L 6,1 L 6,15 L 3,15 Z M 10,1 L 13,1 L 13,15 L 10,15 Z");

    public static Geometry ForNode(ArchiveNode node) => node switch
    {
        ArchiveFolderNode => Folder,
        ArchiveFileNode file when file.Extension.Equals(".bsp", StringComparison.OrdinalIgnoreCase) => Map,
        ArchiveFileNode file when file.Extension.Equals(".mdl", StringComparison.OrdinalIgnoreCase) => Model,
        ArchiveFileNode file when ArchivePreviewBuilder.SupportsAudioExtension(file.Extension) => Audio,
        _ => Document,
    };
}
