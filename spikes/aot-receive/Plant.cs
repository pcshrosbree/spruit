#if PLANT_WARNINGS
using Amqp;
using Amqp.Serialization;

namespace Spruit.Spikes.AotReceive;

// Calls that native AOT must warn about. check_aot.py lists the warnings it expects from each.
internal static class Plant
{
    public static void Run(string[] args)
    {
        // A trim warning in this program: the analysis cannot see which type is asked for.
        Console.WriteLine(Type.GetType(args[0]));

        // Trim and AOT warnings inside a library: AMQP Lite's serializer uses reflection and does not
        // say so in its annotations. Only the native compiler can report these, not the C# compiler.
        AmqpSerializer.Serialize(new ByteBuffer(64, true), args);
    }
}
#endif
