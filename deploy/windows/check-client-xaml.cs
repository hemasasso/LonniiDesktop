// Run by build-installer.ps1 as `dotnet run check-client-xaml.cs -- <Lonnii.Client.dll>`.
// Exits 1 when the compiled-XAML resource is missing or nearly empty (a publish once produced a
// 12-byte one and the app died at startup). Reads the PE metadata instead of loading the assembly:
// Windows PowerShell 5 cannot load a ReadyToRun DLL (BadImageFormatException).
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

var path = args[0];
using var pe = new PEReader(File.OpenRead(path));
var md = pe.GetMetadataReader();
foreach (var handle in md.ManifestResources)
{
    var res = md.GetManifestResource(handle);
    if (md.GetString(res.Name) != "Lonnii.Client.g.resources" || !res.Implementation.IsNil) continue;

    var dir = pe.PEHeaders.CorHeader!.ResourcesDirectory;
    var block = pe.GetSectionData(dir.RelativeVirtualAddress).GetReader((int)res.Offset, 4);
    var length = block.ReadInt32();
    Console.WriteLine($"Lonnii.Client.g.resources: {length} bytes");
    return length < 10000 ? 1 : 0;
}

Console.WriteLine("Lonnii.Client.g.resources not found");
return 1;
