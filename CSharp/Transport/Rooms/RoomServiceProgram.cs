using System;
using System.Globalization;
using System.Threading;

namespace Netick
{
    /// <summary>The room service as a program of its own: <c>dotnet NetickRoomService.dll [--port 7010] [--promotion
    /// oldest|random] [--delay 0.15] [--detect 4]</c>. Built from these sources by the NetickRoomService project, or by
    /// the Unity editor; in a game it is never called.</summary>
    internal static class RoomServiceProgram
    {
        private static int Main(string[] args)
        {
            var service = new RoomService(Value(args, "--port", RoomService.DefaultPort))
            {
                Promotion           = Text(args, "--promotion") == "random" ? RoomPromotion.Random : RoomPromotion.Oldest,
                ServiceDelaySeconds = Value(args, "--delay", 0.15f),
                DetectSeconds       = Value(args, "--detect", 4f),
            };
            service.Log += Console.WriteLine;
            try
            {
                service.Start();
            }
            catch (System.Net.Sockets.SocketException e)
            {
                Console.Error.WriteLine($"Cannot listen: {e.Message}");
                return 1;
            }

            Console.WriteLine($"Netick room service: promotion {service.Promotion}, service delay {service.ServiceDelaySeconds:0.##} s, " +
                              $"crash detection {service.DetectSeconds:0.##} s. Ctrl+C stops it.");
            using var stop = new ManualResetEventSlim();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stop.Set();
            };
            stop.Wait();
            service.Stop();
            return 0;
        }

        private static string Text(string[] args, string name)
        {
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i] == name)
                    return args[i + 1].ToLowerInvariant();
            return null;
        }

        private static int Value(string[] args, string name, int fallback)
            => int.TryParse(Text(args, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;

        private static float Value(string[] args, string name, float fallback)
            => float.TryParse(Text(args, name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : fallback;
    }
}
