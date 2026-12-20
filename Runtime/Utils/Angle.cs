using System;
using UnityEngine;

namespace Netick.Unity
{
    /// <summary>An angle in degrees that wraps to [0, 360). It converts to and from <c>float</c> implicitly. A
    /// <c>[Networked, Smooth]</c> Angle interpolates the short way round: 350° to 10° turns 20° forward.
    ///
    /// <para>As a [Networked] property it is kept to the property's precision.</para></summary>
    [Serializable]
    public struct Angle : IEquatable<Angle>
    {
        [SerializeField] private float _degrees;   // one float: a draw writes an Angle as a float

        public Angle(float degrees) => _degrees = Wrap(degrees);

        /// <summary>The angle in degrees, in [0, 360).</summary>
        public float Value
        {
            get => Wrap(_degrees);
            set => _degrees = Wrap(value);
        }

        /// <summary><paramref name="angle"/> degrees brought into [0, 360).</summary>
        public static float Wrap(float angle)
        {
            if (float.IsNaN(angle) || float.IsInfinity(angle))
                return 0f;
            angle %= 360f;
            if (angle < 0f)
                angle += 360f;
            return angle == 0f || angle >= 360f ? 0f : angle;
        }

        public static Angle operator +(Angle a, Angle b) => new Angle(a.Value + b.Value);
        public static Angle operator -(Angle a, Angle b) => new Angle(a.Value - b.Value);
        public static Angle operator *(Angle a, float scalar) => new Angle(a.Value * scalar);
        public static Angle operator /(Angle a, float scalar) => new Angle(a.Value / scalar);
        public static implicit operator Angle(float degrees) => new Angle(degrees);
        public static implicit operator float(Angle angle) => angle.Value;

        public bool            Equals(Angle other) => Value == other.Value;
        public override bool   Equals(object obj)  => obj is Angle other && Equals(other);
        public override int    GetHashCode()       => Value.GetHashCode();
        public override string ToString()          => $"{Value}°";
    }
}
