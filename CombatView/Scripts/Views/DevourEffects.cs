using System;
using System.Collections.Generic;
using CombatSimulation.Core;
using CombatSimulation.Physics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CombatView.Views
{
    // What a black hole sucks in shrinks into it (docs/combat_simulator/core_weapons.md, "Black hole pull"). A ship,
    // drone or decoy leaves a copy of its sprites at the hit, dead or alive: a survivor teleports, a dead one
    // disappears without death effects. An asteroid always dies, so its own root shrinks. Each item moves to the hole's
    // current centre (the last one after the hole is gone), shrinks to 0 and spins faster over the hole's
    // BlackHoleView.DevourTime.
    public sealed class DevourEffects : IDisposable
    {
        public delegate bool HoleCentre(EntityId hole, out Vec2 centre);

        public DevourEffects(Torus torus, Transform parent, HoleCentre holeCentre)
        {
            _torus = torus;
            _parent = parent;
            _holeCentre = holeCentre;
        }

        // A copy of the enabled sprite renderers of source, at its pose. Sources without sprites leave nothing.
        public void AddCopy(GameObject source, Vector2 position, float degrees, EntityId hole, Vec2 centre, float duration)
        {
            if (!source)
                return;

            var copy = new GameObject("Devoured");
            copy.transform.SetParent(_parent, false);
            var origin = source.transform;
            var renderers = source.GetComponentsInChildren<SpriteRenderer>(false);
            foreach (var renderer in renderers)
            {
                if (!renderer.enabled || !renderer.sprite)
                    continue;

                var part = new GameObject(renderer.name);
                part.transform.SetParent(copy.transform, false);
                part.transform.localPosition = origin.InverseTransformPoint(renderer.transform.position);
                part.transform.localRotation = Quaternion.Inverse(origin.rotation) * renderer.transform.rotation;
                part.transform.localScale = Divide(renderer.transform.lossyScale, origin.lossyScale);

                var target = part.AddComponent<SpriteRenderer>();
                target.sprite = renderer.sprite;
                target.color = renderer.color;
                target.sharedMaterial = renderer.sharedMaterial;
                target.sortingLayerID = renderer.sortingLayerID;
                target.sortingOrder = renderer.sortingOrder;
                target.flipX = renderer.flipX;
                target.flipY = renderer.flipY;
                if (renderer.HasPropertyBlock())
                {
                    _block ??= new MaterialPropertyBlock();
                    renderer.GetPropertyBlock(_block);
                    target.SetPropertyBlock(_block);
                }
            }

            if (copy.transform.childCount == 0)
            {
                Object.Destroy(copy);
                return;
            }

            Add(copy, origin.localScale.x, position, degrees, hole, centre, duration);
        }

        // Takes the root: it shrinks from its own scale and is destroyed at the end.
        public void AddRoot(GameObject root, Vector2 position, float degrees, EntityId hole, Vec2 centre, float duration)
        {
            if (root)
                Add(root, root.transform.localScale.x, position, degrees, hole, centre, duration);
        }

        // An item still shrinks into the hole; the hole waits for it before its collapse.
        public bool Holds(EntityId hole)
        {
            foreach (var item in _items)
                if (item.Hole == hole)
                    return true;
            return false;
        }

        public void Update(float deltaTime, Vector2 anchor)
        {
            for (var i = _items.Count - 1; i >= 0; --i)
            {
                var item = _items[i];
                item.Time += deltaTime;
                if (_holeCentre(item.Hole, out var centre))
                    item.Centre = centre;

                var t = Mathf.Clamp01(item.Time / item.Duration);
                if (t >= 1f || !item.Root)
                {
                    if (item.Root)
                        Object.Destroy(item.Root);
                    _items.RemoveAt(i);
                    continue;
                }

                // It falls in faster and faster: the way and the spin by t², the size by (1 - t)².
                var fall = t * t;
                var point = item.Centre + _torus.Delta(item.Centre, item.Start) * (1f - fall);
                var shrink = (1f - t) * (1f - t);
                var transform = item.Root.transform;
                transform.SetPositionAndRotation(Placement.NearestImage(_torus, anchor, point),
                    Quaternion.Euler(0f, 0f, item.Degrees + SpinDegrees * fall));
                transform.localScale = Vector3.one * (item.Scale * shrink);
            }
        }

        public void Dispose()
        {
            foreach (var item in _items)
                if (item.Root)
                    Object.Destroy(item.Root);
            _items.Clear();
        }

        private void Add(GameObject root, float scale, Vector2 position, float degrees, EntityId hole, Vec2 centre,
            float duration)
        {
            root.transform.SetPositionAndRotation(position, Quaternion.Euler(0f, 0f, degrees));
            _items.Add(new Item
            {
                Root = root,
                Hole = hole,
                Start = new Vec2(position.x, position.y),
                Centre = centre,
                Scale = scale,
                Degrees = degrees,
                Duration = Mathf.Max(duration, MinDuration),
            });
        }

        private static Vector3 Divide(Vector3 value, Vector3 by) => new Vector3(
            by.x != 0f ? value.x / by.x : 0f, by.y != 0f ? value.y / by.y : 0f, by.z != 0f ? value.z / by.z : 1f);

        private sealed class Item
        {
            public GameObject Root;
            public EntityId Hole;
            public Vec2 Start;
            public Vec2 Centre;
            public float Scale;
            public float Degrees;
            public float Duration;
            public float Time;
        }

        // One full turn over the fall.
        private const float SpinDegrees = 360f;
        private const float MinDuration = 0.05f;

        private readonly Torus _torus;
        private readonly Transform _parent;
        private readonly HoleCentre _holeCentre;
        private readonly List<Item> _items = new List<Item>();
        private MaterialPropertyBlock _block;
    }
}
