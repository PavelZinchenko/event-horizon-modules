using System;
using System.Collections.Generic;
using CombatSimulation.Physics;
using UnityEngine;

namespace CombatView
{
    // The sound output of the combat scene: the adapter implements it on ISoundPlayer, so this module needs no database
    // types. Sound ID 0 is an anonymous sound. Volume: 0 to 1, a share of the game's sound volume. Pan: -1 (left) to 1
    // (right).
    public interface ISoundOutput
    {
        void Play(AudioClip clip, int soundId, bool loop, float volume, float pan);

        // A new volume and pan for a running sound with an ID.
        void SetMix(int soundId, float volume, float pan);
        void Stop(int soundId);
    }

    // A clip with its loop flag; the adapter resolves both from the clip name (legacy AudioClipId: a '*' loops).
    public readonly struct SoundClip
    {
        public SoundClip(AudioClip clip, bool loop)
        {
            Clip = clip;
            Loop = loop;
        }

        public readonly AudioClip Clip;
        public readonly bool Loop;
        public bool IsEmpty => !Clip;
    }

    // The sounds of one battle. A sound that its owner stops later (a loop, or a sound that ends with its bullet) gets
    // an ID of its own, so it never stops another; Dispose stops every one still running.
    // A sound at a point plays at full volume inside the camera view and fades out over FadeDistance view widths
    // outside it. The pan follows the horizontal offset from the listener (the player ship). A sound without a point
    // plays at full volume in the centre, as in legacy.
    public sealed class CombatSounds : IDisposable
    {
        public CombatSounds(ISoundOutput output, Torus torus)
        {
            _output = output;
            _torus = torus;
        }

        // Once per frame: the area the camera shows and the point the pan is centred on, in drawn coordinates. Without
        // a view (before the first call) every sound plays at full volume in the centre. The running sounds that follow
        // an active transform get their new volume and pan.
        public void Listen(Rect view, Vector2 listener)
        {
            _view = view;
            _listener = listener;
            if (_output == null)
                return;

            foreach (var pair in _running)
            {
                var sound = pair.Value;
                if (!sound.Follow || !sound.Follow.gameObject.activeInHierarchy)
                    continue;

                Mix((Vector2)sound.Follow.position, out var volume, out var pan);
                if (Mathf.Abs(volume - sound.Volume) < MixStep && Mathf.Abs(pan - sound.Pan) < MixStep)
                    continue;

                sound.Volume = volume;
                sound.Pan = pan;
                _output.SetMix(pair.Key, volume, pan);
            }
        }

        public void Play(SoundClip sound) => Play(sound, null);

        // A plain sound at a point. Too far off screen, it does not play.
        public void Play(SoundClip sound, Vector2? point)
        {
            if (_output == null || sound.IsEmpty)
                return;

            Mix(point, out var volume, out var pan);
            if (volume < MinVolume)
                return;

            _output.Play(sound.Clip, 0, sound.Loop, volume, pan);
        }

        public int Start(SoundClip sound) => Start(sound, null, null);

        // 0 without a clip or an output. Stop takes the ID. It starts at the point, or in the centre without one, and
        // then follows the transform while it is active. A started sound plays even when it is silent: it can come
        // into view.
        public int Start(SoundClip sound, Vector2? point, Transform follow)
        {
            if (_output == null || sound.IsEmpty)
                return 0;

            Mix(point, out var volume, out var pan);
            var id = _nextId++;
            _running.Add(id, new Running { Follow = follow, Volume = volume, Pan = pan });
            _output.Play(sound.Clip, id, sound.Loop, volume, pan);
            return id;
        }

        public void Stop(int id)
        {
            if (_running.Remove(id))
                _output.Stop(id);
        }

        public void Dispose()
        {
            foreach (var id in _running.Keys)
                _output.Stop(id);
            _running.Clear();
        }

        private void Mix(Vector2? point, out float volume, out float pan)
        {
            volume = 1f;
            pan = 0f;
            if (!point.HasValue || _view.width <= 0f || _view.height <= 0f)
                return;

            // The image of the point nearest to the view: a point from the core is in canonical torus coordinates.
            var centre = _view.center;
            var position = Placement.NearestImage(_torus, centre, new Vec2(point.Value.x, point.Value.y));
            var dx = Mathf.Max(0f, Mathf.Abs(position.x - centre.x) - 0.5f * _view.width);
            var dy = Mathf.Max(0f, Mathf.Abs(position.y - centre.y) - 0.5f * _view.height);
            volume = Mathf.Clamp01(1f - Mathf.Sqrt(dx * dx + dy * dy) / (FadeDistance * _view.width));

#if UNITY_EDITOR || !UNITY_ANDROID && !UNITY_IOS
            // Phone speakers have little stereo separation. The editor pans with any build target.
            pan = Mathf.Clamp((position.x - _listener.x) / (0.5f * _view.width), -MaxPan, MaxPan);
#endif
        }

        private sealed class Running
        {
            public Transform Follow;
            public float Volume;
            public float Pan;
        }

        // Legacy combat uses object hash codes as IDs; it never runs together with this scene.
        private const int FirstId = 0x43560000;

        // The fade outside the view, in view widths.
        private const float FadeDistance = 3.0f;
        private const float MaxPan = 0.6f;

        // A plain sound quieter than this does not take a voice.
        private const float MinVolume = 0.05f;

        // A running sound gets a new mix when its volume or pan changes by this much.
        private const float MixStep = 0.02f;

        private readonly ISoundOutput _output;
        private readonly Torus _torus;
        private readonly Dictionary<int, Running> _running = new Dictionary<int, Running>();
        private int _nextId = FirstId;
        private Rect _view;
        private Vector2 _listener;
    }
}
