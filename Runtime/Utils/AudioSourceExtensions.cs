using System.Runtime.CompilerServices;
using UnityEngine;

namespace Netick.Unity
{
    /// <summary>Play a sound only in a visible sandbox, so one played by every sandbox of a process is heard once.</summary>
    public static class AudioSourceExtensions
    {
        /// <summary>AudioSource.PlayOneShot, when <paramref name="sandbox"/> is visible.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void NetworkPlayOneShot(this AudioSource audioSource, NetworkSandbox sandbox, AudioClip clip, float volumeScale = 1f)
        {
            if (sandbox.IsVisible)
                audioSource.PlayOneShot(clip, volumeScale);
        }

        /// <summary>AudioSource.Play, when <paramref name="sandbox"/> is visible, after <paramref name="delay"/> samples at 44.1 kHz.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void NetworkPlay(this AudioSource audioSource, NetworkSandbox sandbox, ulong delay = 0)
        {
            if (!sandbox.IsVisible)
                return;
            if (delay == 0)
                audioSource.Play();
            else
                audioSource.PlayDelayed(delay / 44100f);
        }

        /// <summary>AudioSource.PlayScheduled, when <paramref name="sandbox"/> is visible.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void NetworkPlayScheduled(this AudioSource audioSource, NetworkSandbox sandbox, double time)
        {
            if (sandbox.IsVisible)
                audioSource.PlayScheduled(time);
        }
    }
}
