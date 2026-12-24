using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Netick
{
    /// <summary>Networks to start from; see <see cref="NetworkConditions.From"/>. Rough figures for trying a
    /// game, not measurements of any provider.</summary>
    public enum NetworkPreset
    {
        Perfect,
        Lan,
        Fiber,
        Broadband,
        WiFi,
        CrowdedWiFi,
        Mobile5G,
        Mobile4G,
        Mobile3G,
        SatelliteLowOrbit,
        SatelliteGeostationary,
        OtherContinent,
        Terrible
    }

    /// <summary>Network conditions to simulate on connections (see <see cref="SimulatedTransport"/>), so a game can be
    /// tried on networks worse than the developer's. Each direction of each connection draws its own delays and losses;
    /// figures are one way, so RTT includes latency twice. Change them at any time: the next datagram follows
    /// them.</summary>
    [Serializable]
    public sealed class NetworkConditions : IEquatable<NetworkConditions>
    {
        /// <summary>Milliseconds added to every datagram, each way.</summary>
        public int LatencyMs;

        /// <summary>How far delays wander above <see cref="LatencyMs"/>: about two datagrams in three arrive
        /// within this many milliseconds of it, nearly all within three times it. Datagrams keep their order,
        /// so a late one holds back those behind it, as in a real queue.</summary>
        public int JitterMs;

        /// <summary>The share of datagrams lost, 0 to 1, on average.</summary>
        public float PacketLoss;

        /// <summary>How many datagrams in a row a loss takes, on average: 1 loses them one at a time, more
        /// loses them in bursts, as Wi-Fi and mobile connections do.</summary>
        public float LossBurst = 1f;

        /// <summary>The share of datagrams, 0 to 1, held back so later ones overtake them.</summary>
        public float Reordering;

        /// <summary>The share of datagrams, 0 to 1, that arrive twice.</summary>
        public float Duplication;

        /// <summary>Seconds between lag spikes, on average; 0 has none.</summary>
        public float SpikeIntervalSeconds;

        /// <summary>Milliseconds a lag spike stalls the connection: what is sent meanwhile arrives together after it.</summary>
        public int SpikeMs;

        /// <summary>Drop every datagram and keepalive in both directions, as an unplugged cable, so the connection times out.</summary>
        public bool Cut;

        /// <summary>Nothing is simulated.</summary>
        public bool IsPerfect
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !Cut && LatencyMs <= 0 && JitterMs <= 0 && PacketLoss <= 0f && Reordering <= 0f && Duplication <= 0f &&
                   (SpikeMs <= 0 || SpikeIntervalSeconds <= 0f);
        }

        public NetworkConditions Clone() => (NetworkConditions)MemberwiseClone();

        /// <summary>Take every value from <paramref name="other"/>.</summary>
        public void CopyFrom(NetworkConditions other)
        {
            LatencyMs            = other.LatencyMs;
            JitterMs             = other.JitterMs;
            PacketLoss           = other.PacketLoss;
            LossBurst            = other.LossBurst;
            Reordering           = other.Reordering;
            Duplication          = other.Duplication;
            SpikeIntervalSeconds = other.SpikeIntervalSeconds;
            SpikeMs              = other.SpikeMs;
            Cut                  = other.Cut;
        }

        /// <summary>A new copy of a preset's conditions.</summary>
        public static NetworkConditions From(NetworkPreset preset) => preset switch
        {
            NetworkPreset.Lan => Make(1, 1, 0f, 1f),
            NetworkPreset.Fiber => Make(8, 2, 0.001f, 1f),
            NetworkPreset.Broadband => Make(20, 5, 0.005f, 1.5f),
            NetworkPreset.WiFi => Make(15, 10, 0.01f, 2f, reorder: 0.001f, spikeEvery: 30f, spikeMs: 150),
            NetworkPreset.CrowdedWiFi => Make(30, 25, 0.04f, 3f, reorder: 0.005f, duplicate: 0.001f, spikeEvery: 8f, spikeMs: 300),
            NetworkPreset.Mobile5G => Make(15, 6, 0.005f, 2f),
            NetworkPreset.Mobile4G => Make(35, 15, 0.01f, 2f, reorder: 0.002f, spikeEvery: 20f, spikeMs: 200),
            NetworkPreset.Mobile3G => Make(90, 40, 0.03f, 3f, reorder: 0.005f, spikeEvery: 10f, spikeMs: 500),
            NetworkPreset.SatelliteLowOrbit => Make(25, 10, 0.01f, 2f, spikeEvery: 15f, spikeMs: 120),
            NetworkPreset.SatelliteGeostationary => Make(300, 20, 0.01f, 1.5f),
            NetworkPreset.OtherContinent => Make(80, 5, 0.005f, 1f),
            NetworkPreset.Terrible => Make(150, 60, 0.1f, 4f, reorder: 0.05f, duplicate: 0.01f, spikeEvery: 5f, spikeMs: 800),
            _ => new NetworkConditions(),
        };

        /// <summary>The preset these conditions are, if they are one.</summary>
        public bool TryGetPreset(out NetworkPreset preset)
        {
            foreach (NetworkPreset p in Presets)
                if (Equals(From(p)))
                {
                    preset = p;
                    return true;
                }

            preset = default;
            return false;
        }

        public static readonly NetworkPreset[] Presets = (NetworkPreset[])Enum.GetValues(typeof(NetworkPreset));

        /// <summary>A preset's name as a person would write it.</summary>
        public static string NameOf(NetworkPreset preset) => preset switch
        {
            NetworkPreset.Lan => "LAN",
            NetworkPreset.WiFi => "Wi-Fi",
            NetworkPreset.CrowdedWiFi => "Crowded Wi-Fi",
            NetworkPreset.Mobile5G => "5G",
            NetworkPreset.Mobile4G => "4G",
            NetworkPreset.Mobile3G => "3G",
            NetworkPreset.SatelliteLowOrbit => "Satellite (low orbit)",
            NetworkPreset.SatelliteGeostationary => "Satellite (geostationary)",
            NetworkPreset.OtherContinent => "Another continent",
            _ => preset.ToString(),
        };

        private static NetworkConditions Make(
            int   latency,
            int   jitter,
            float loss,
            float burst,
            float reorder    = 0f,
            float duplicate  = 0f,
            float spikeEvery = 0f,
            int   spikeMs    = 0)
            => new()
            {
                LatencyMs            = latency,
                JitterMs             = jitter,
                PacketLoss           = loss,
                LossBurst            = burst,
                Reordering           = reorder,
                Duplication          = duplicate,
                SpikeIntervalSeconds = spikeEvery,
                SpikeMs              = spikeMs,
            };

        public bool Equals(NetworkConditions o) => o != null && Cut == o.Cut && LatencyMs == o.LatencyMs && JitterMs == o.JitterMs && PacketLoss == o.PacketLoss &&
                                                   LossBurst == o.LossBurst && Reordering == o.Reordering && Duplication == o.Duplication &&
                                                   SpikeIntervalSeconds == o.SpikeIntervalSeconds && SpikeMs == o.SpikeMs;

        public override bool Equals(object obj) => obj is NetworkConditions o && Equals(o);
        public override int  GetHashCode()      => HashCode.Combine(HashCode.Combine(LatencyMs, JitterMs, PacketLoss, LossBurst, Reordering, Duplication, SpikeIntervalSeconds, SpikeMs), Cut);

        public override string ToString() => Cut ? "Cut"
            : TryGetPreset(out NetworkPreset p) ? NameOf(p)
            : $"{LatencyMs}±{JitterMs} ms, {PacketLoss:P1} loss";
    }

    internal sealed class ConditionSimulator
    {
        private static int _seeds = Environment.TickCount;

        private readonly Random _random  = new(Interlocked.Add(ref _seeds, 0x2545F491));
        private bool            _inBurst;
        private double          _lastDue;
        private double          _spikeAt = -1, _spikeEnd;

        public bool Pass(NetworkConditions c, double now, out double due, out double copyDue)
        {
            due = copyDue = 0;
            if (Lost(c))
                return false;
            due = now + c.LatencyMs / 1000.0 + Wander(c.JitterMs);
            due = Math.Max(due, SpikeEnd(c, now));
            if (c.Reordering > 0f && _random.NextDouble() < c.Reordering)
                due += (1.0 + 2.0 * _random.NextDouble()) * Math.Max(c.JitterMs, 10) / 1000.0;
            else
                due = _lastDue = Math.Max(due, _lastDue);
            if (c.Duplication > 0f && _random.NextDouble() < c.Duplication)
                copyDue = due + Wander(Math.Max(c.JitterMs, 1));
            return true;
        }

        public bool Lost(NetworkConditions c)
        {
            if (c.Cut)
            {
                _inBurst = true;
                return true;
            }

            float p = c.PacketLoss;
            if (p <= 0f || p >= 1f)
            {
                _inBurst = p >= 1f;
                return _inBurst;
            }

            float burst = Math.Max(1f, c.LossBurst);
            if (burst <= 1.0001f)
                return _random.NextDouble() < p;
            // Out of a burst it starts one at the rate that makes the share lost p; each loss ends it with 1/burst.
            double start = Math.Min(1.0, p / (burst * (1.0 - p))), end = 1.0 / burst;
            _inBurst = _inBurst ? _random.NextDouble() >= end : _random.NextDouble() < start;
            return _inBurst;
        }

        private double Wander(int jitterMs)
        {
            if (jitterMs <= 0)
                return 0;
            double u1 = 1.0 - _random.NextDouble(), u2 = _random.NextDouble();
            return Math.Abs(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2)) * jitterMs / 1000.0;
        }

        private double SpikeEnd(NetworkConditions c, double now)
        {
            if (c.SpikeMs <= 0 || c.SpikeIntervalSeconds <= 0f)
            {
                _spikeAt = -1;
                return 0;
            }

            if (_spikeAt < 0)
                _spikeAt = now + Interval(c);
            while (now >= _spikeAt)
            {
                _spikeEnd = _spikeAt + c.SpikeMs / 1000.0;
                _spikeAt  = _spikeEnd + Interval(c);
            }

            return now < _spikeEnd ? _spikeEnd + c.LatencyMs / 1000.0 : 0;
        }

        private double Interval(NetworkConditions c) => -Math.Log(1.0 - _random.NextDouble()) * c.SpikeIntervalSeconds;
    }
}
