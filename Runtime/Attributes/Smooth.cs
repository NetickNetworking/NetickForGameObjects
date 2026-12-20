using System;

namespace Netick.Unity
{
    /// <summary>Render-interpolate a <see cref="Networked"/> property: a float, double, Vector2/3/4,
    /// Color, Quaternion or Angle. A whole number of up to four bytes, an enum of one, a bool or a NetworkBool has nothing between two values, so it shows
    /// the one its object's drawn pose is nearer to, and changes when that gets there rather than as it
    /// arrives. Any other type is a codegen error.
    ///
    /// <para>Prediction-error correction is ON by default and fully automatic: when a reconcile
    /// moves an object this peer predicted, the error is applied in RENDER space on top of the
    /// interpolation, so the object glides onto the corrected value instead of snapping while the
    /// simulation still rebases hard.</para>
    ///
    /// <para>During NetworkRender the property reads its interpolated value, and everywhere else the simulation's. For
    /// a curve of your own, <see cref="NetworkBehaviour.TryGetInterpolator{T}"/> gives the property's
    /// <see cref="Interpolator{T}"/> by name.</para></summary>
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class Smooth : Attribute
    {
        public readonly bool                ErrorCorrection;
        public readonly InterpolationSource Source;
        public readonly float               Correction;
        public readonly float               TeleportThreshold;
        public readonly bool                IsAngle;
        public readonly bool                InterpolateStateOwner;

        /// <param name="errorCorrection">Glide a corrected misprediction into place rather than
        /// snapping. Only objects that render their OWN prediction can have an error at all, so this
        /// costs a plain proxy nothing. When the state owner or input owner changes, the value shown also
        /// glides from where it was onto the one shown from then on. A whole number, an enum or a bool takes the
        /// corrected value at once.</param>
        /// <param name="source">Which timeline to interpolate on. <see cref="InterpolationSource.Auto"/>
        /// follows what the object renders from — own/predicted use the local timeline, someone
        /// else's object uses the anti-jitter playback head — and is right for almost everything.
        /// Name <see cref="InterpolationSource.Remote"/> for a property only a remote peer writes on
        /// an object this peer predicts, so it follows the visual timeline instead of the
        /// prediction.</param>
        /// <param name="correction">Error decay rate, 1/seconds — roughly 1/rate to converge. 0 takes
        /// the default, 10.</param>
        /// <param name="teleportThreshold">Error past which the correction is dropped so the object
        /// snaps, catching an un-signalled teleport. Metres for a position, RADIANS for a rotation,
        /// DEGREES for an <paramref name="angle"/>. 0 takes the default: 2 metres, or 1 radian
        /// (about 57°) for a rotation or an angle.</param>
        /// <param name="angle">This float is an angle in DEGREES, so interpolate it the short way round
        /// the circle — 170 to −170 is 20° forward, not 340° back. Required on any wrapped angle: plain
        /// lerp spins the long way for one frame every time the value crosses the seam. Only valid on a
        /// float; anything else is a codegen error. An <see cref="Angle"/> property is smoothed this way
        /// without it.
        /// <para>A yaw/pitch pair is how you replicate a character's orientation in 2 words instead of a
        /// quaternion's 4.</para></param>
        /// <param name="interpolateStateOwner">False: on its state owner the property reads its current value
        /// in NetworkRender instead of the interpolation between the last two ticks. For a value the state
        /// owner changes every frame, in Update, rather than on ticks. Proxies interpolate it either way.</param>
        public Smooth(
            bool                errorCorrection       = true,
            InterpolationSource source                = InterpolationSource.Auto,
            float               correction            = 0f,
            float               teleportThreshold     = 0f,
            bool                angle                 = false,
            bool                interpolateStateOwner = true)
        {
            ErrorCorrection       = errorCorrection;
            Source                = source;
            Correction            = correction;
            TeleportThreshold     = teleportThreshold;
            IsAngle               = angle;
            InterpolateStateOwner = interpolateStateOwner;
        }
    }
}
