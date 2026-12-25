using System.Globalization;
using Spruit.Spikes.Allocations;

// Usage: allocations bytes|gc FILE [--passes N] [--hold BLOCKS] [--fresh] [--plant]
//   bytes  what each step of a read allocates on this thread, and where it comes from
//   gc     what a long read does to the garbage collector
//   --hold   keeps the events of this many blocks, as a slow consumer does
//   --fresh  makes a new batch for each file, as the public read does
//   --plant  allocates one array of 24 bytes for each event, on purpose: `bytes` has to find it
string mode = args[0];
byte[] file = File.ReadAllBytes(args[1]);
int passes = Number("--passes", 12);
int hold = Number("--hold", 0);
Reading reading = new(file, args.Contains("--plant"), hold, args.Contains("--fresh"));

switch (mode)
{
    case "bytes":
        BytesReport.Run(reading, passes);
        break;
    case "gc":
        GcReport.Run(reading, passes);
        break;
    default:
        Console.Error.WriteLine($"No mode {mode}.");
        return 2;
}
return 0;

int Number(string name, int otherwise)
{
    int at = Array.IndexOf(args, name);
    return at < 0 ? otherwise : int.Parse(args[at + 1], CultureInfo.InvariantCulture);
}
