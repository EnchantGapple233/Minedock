using System.IO.Compression;

var destination = Path.GetFullPath(args[1]);
Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
try
{
    using (var source = File.OpenRead(args[0]))
    using (var output = File.Create(temporary))
    using (var encoder = new BrotliStream(output, CompressionLevel.SmallestSize))
        source.CopyTo(encoder);
    File.Move(temporary, destination, true);
}
finally { File.Delete(temporary); }
