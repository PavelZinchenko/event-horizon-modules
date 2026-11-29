using CombatView.Effects;
using UnityEngine;

namespace CombatView.Views
{
    // The core black hole (docs/combat_simulator/core_weapons.md, "Black hole pull"): a quad with the procedural
    // horizon shader replaces the particles of the legacy WormHole prefab. The growth is legacy ParticleSystemView's:
    // the hole grows in after its spawn and shrinks with its life. The ring takes the look's colour through a property
    // block, so the instances share the prefab material. The renderer bends the background around it by LensRadius and
    // LensStrength.
    // The BulletPrefab record replaces the defaults: Size the lens radius, Deformation the lens strength, Margins the
    // horizon radius (the mapper's collider radius). A Size at the database minimum (0.01, an unset field) or a
    // Deformation of 0 keeps the prefab's value.
    public class BlackHoleView : BaseView
    {
        [SerializeField] private Transform _view;
        [SerializeField] private MeshRenderer _renderer;
        [Range(0f, 1f)][SerializeField] private float _minScale = 0.5f;
        [SerializeField] private float _growthRate = 5f;

        [SerializeField] private Color _baseColor = Color.white;
        [SerializeField] private ColorMode _colorMode = ColorMode.TakeFromOwner;

        // The lens radius as a share of the drawn root scale, and the Einstein radius as a share of the lens radius.
        // Defaults for a record without Size or Deformation; Initialize replaces them on the template.
        [SerializeField] private float _lensRadius = 1f;
        [Range(0f, 1f)][SerializeField] private float _lensStrength = 0.4f;

        // The seconds in which what the hole sucks in shrinks into it (DevourEffects), and the seconds of the collapse
        // after its removal.
        [SerializeField] private float _devourTime = 0.4f;
        [SerializeField] private float _collapseTime = 0.5f;

        // The drawn share of the root scale: 0 at the spawn, 1 when grown, down to the minimum scale at the end of life.
        public float Growth => Scale;

        // The renderer reads them every frame, so an instance edited in Play mode bends at once.
        public float LensRadius => _lensRadius;
        public float LensStrength => _lensStrength;
        public float DevourTime => _devourTime;

        // After the hole's removal the renderer keeps the view at its last pose. It waits while something still shrinks
        // into the hole, then starts the collapse: the growth falls from its value to 0, slowly at first.
        public void StartCollapse()
        {
            if (_collapse >= 0f)
                return;
            _collapse = 1f;
            _collapseFrom = Scale;
        }

        public bool IsCollapsed => _collapse == 0f;

        // horizonRadius: the collider radius at root scale 1. The quad scales so that the material's disc has that radius.
        public void Initialize(Color color, ColorMode colorMode, float lensRadius, float horizonRadius, float lensStrength)
        {
            _baseColor = color;
            _colorMode = colorMode;
            if (lensRadius > UnsetSize) _lensRadius = lensRadius;
            if (lensStrength != 0f) _lensStrength = Mathf.Abs(lensStrength);

            var disc = _renderer ? _renderer.sharedMaterial.GetFloat(HorizonRadiusProperty) * QuadHalfSize : 0f;
            if (horizonRadius > 0f && disc > 0f)
                _view.localScale = Vector3.one * (horizonRadius / disc);
        }

        public override void Dispose()
        {
            Opacity = 1.0f;
            Scale = 0f;
            _maturity = 0f;
            _collapse = NoCollapse;
        }

        public override void UpdateView(float elapsedTime)
        {
            if (_collapse >= 0f)
            {
                _collapse = _collapseTime > 0f ? Mathf.Max(0f, _collapse - elapsedTime / _collapseTime) : 0f;
                var left = 1f - _collapse;
                Scale = _collapseFrom * (1f - left * left);
            }
            else if (_maturity < 1f)
            {
                _maturity = Mathf.Min(1f, _maturity + _growthRate * elapsedTime);
                Scale = GetScale();
            }

            base.UpdateView(elapsedTime);
        }

        protected override void UpdateLife(float life) => Scale = GetScale();

        private float GetScale() => _maturity * (_minScale + (1f - (1f - Life) * (1f - Life)) * (1f - _minScale));

        protected override void UpdatePosition(Vector2 position) => _view.localPosition = position;
        protected override void UpdateRotation(float rotation) => _view.localEulerAngles = new Vector3(0, 0, rotation);
        protected override void UpdateSize(float size) => _view.localScale = _initialSize * size * Vector3.one;

        protected override void UpdateColor(Color color)
        {
            if (!_renderer) return;
            _block ??= new MaterialPropertyBlock();
            _renderer.GetPropertyBlock(_block);
            _block.SetColor(ColorProperty, _colorMode.Apply(_baseColor, color));
            _renderer.SetPropertyBlock(_block);
        }

        protected override void OnGameObjectCreated()
        {
            _initialSize = _view.localScale.x;
            Scale = 0f;
        }

        protected override void OnGameObjectDestroyed() => _maturity = 0f;

        private static readonly int ColorProperty = Shader.PropertyToID("_Color");
        private static readonly int HorizonRadiusProperty = Shader.PropertyToID("_HorizonRadius");

        // The built-in Quad mesh spans -0.5 to 0.5. The database clamps Size to 0.01 or more, so an unset Size reads 0.01.
        private const float QuadHalfSize = 0.5f;
        private const float UnsetSize = 0.01f;
        private const float NoCollapse = -1f;

        private float _maturity;
        private float _collapse = NoCollapse;
        private float _collapseFrom;
        private float _initialSize;
        private MaterialPropertyBlock _block;
    }
}
