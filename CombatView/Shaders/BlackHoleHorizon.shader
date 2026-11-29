// The horizon of the core black hole (docs/combat_simulator/core_weapons.md, "Black hole pull") on a quad, with no
// texture. A black disc covers the lens centre; a thin ring in _Color glows at its edge and fades out before the quad
// edge. Premultiplied alpha: the disc darkens, the glow adds. The combat background shaders draw the lens itself.
Shader "CombatView/BlackHoleHorizon"
{
	Properties
	{
		_Color("Ring colour", Color) = (1,1,1,1)
		_HorizonRadius("Horizon radius (share of the quad half size)", Range(0, 1)) = 0.4
		_RingWidth("Ring width", Range(0.001, 0.5)) = 0.03
		_RingBrightness("Ring brightness", Float) = 1.5
		_GlowWidth("Glow width", Range(0.001, 1)) = 0.15
		_GlowBrightness("Glow brightness", Float) = 0.4
	}

	SubShader
	{
		Tags { "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="True" "PreviewType"="Plane" }
		Cull Off
		ZWrite Off
		Blend One OneMinusSrcAlpha

		Pass
		{
			CGPROGRAM

			#pragma vertex vert
			#pragma fragment frag
			#include "UnityCG.cginc"

			struct appdata_t {
				float4 vertex : POSITION;
				float2 texcoord : TEXCOORD0;
			};

			// p: the point on the quad, -1 to 1 from the centre.
			struct v2f {
				float4 vertex : SV_POSITION;
				float2 p : TEXCOORD0;
			};

			uniform fixed4 _Color;
			uniform float _HorizonRadius;
			uniform float _RingWidth;
			uniform float _RingBrightness;
			uniform float _GlowWidth;
			uniform float _GlowBrightness;

			v2f vert(appdata_t v)
			{
				v2f o;
				o.vertex = UnityObjectToClipPos(v.vertex);
				o.p = v.texcoord * 2.0 - 1.0;
				return o;
			}

			fixed4 frag(v2f i) : SV_Target
			{
				float r = length(i.p);
				float edge = fwidth(r);
				float disc = 1.0 - smoothstep(_HorizonRadius - edge, _HorizonRadius + edge, r);

				float outside = max(r - _HorizonRadius, 0.0);
				float glow = _RingBrightness * exp(-outside / _RingWidth) + _GlowBrightness * exp(-outside / _GlowWidth);
				glow *= saturate((1.0 - r) * 10.0);

				fixed4 color;
				color.rgb = _Color.rgb * (glow * (1.0 - disc) * _Color.a);
				color.a = disc * _Color.a;
				return color;
			}

			ENDCG
		}
	}
}
