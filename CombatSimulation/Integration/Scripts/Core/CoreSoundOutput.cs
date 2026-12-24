using CombatView;
using GameDatabase.Model;
using Services.Audio;
using Services.Resources;
using UnityEngine;

namespace Combat.Integration.Core
{
    // The combat view's sound output on the game's ISoundPlayer.
    // It also resolves database clip names, as the adapter resolves sprites.
    public sealed class CoreSoundOutput : ISoundOutput
    {
        public CoreSoundOutput(ISoundPlayer soundPlayer, IResourceLocator resourceLocator)
        {
            _soundPlayer = soundPlayer;
            _resourceLocator = resourceLocator;
        }

        public void Play(AudioClip clip, int soundId, bool loop, float volume, float pan) =>
            _soundPlayer.Play(clip, soundId, loop, volume, pan);

        public void SetMix(int soundId, float volume, float pan) => _soundPlayer.SetMix(soundId, volume, pan);
        public void Stop(int soundId) => _soundPlayer.Stop(soundId);

        // Empty for no name or a missing clip. Legacy AudioClipId: a '*' in the name loops the sound.
        public SoundClip Resolve(AudioClipId id) =>
            id ? new SoundClip(_resourceLocator.GetAudioClip(id), id.Loop) : default;

        private readonly ISoundPlayer _soundPlayer;
        private readonly IResourceLocator _resourceLocator;
    }
}
