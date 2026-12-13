Shader "Hidden/Mesh Field Deformers/Heatmap"
{
    SubShader
    {
        Pass
        {
            Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            struct Surface { float4 pos : SV_POSITION; float4 value : COLOR; };
            Surface vert(appdata_full v)
            {
                Surface result;
                result.pos = UnityObjectToClipPos(v.vertex);
                result.value = v.color;
                return result;
            }
            float4 frag(Surface v) : SV_Target { return v.value; }
            ENDCG
        }
    }
}
