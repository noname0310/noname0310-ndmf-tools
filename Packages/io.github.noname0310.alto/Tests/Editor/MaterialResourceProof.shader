Shader "Hidden/Noname/MaterialResourceProof"
{
    Properties
    {
        _Gate ("Gate", Float) = 0
        _ALTODead ("Dead", 2D) = "white" {}
        _ALTOConditional ("Conditional", 2D) = "white" {}
        _ALTOSize ("Size only", 2D) = "white" {}
        _ALTOTransform ("Transform only", 2D) = "white" {}
        _ALTOLoad ("Load", 2D) = "white" {}
        _ALTODimensions ("Dimensions", 2D) = "white" {}
        _ALTOSampler ("Sampler only", 2D) = "white" {}
        _ALTOOther ("Shared sampler consumer", 2D) = "white" {}
        _ALTOGlobal ("Global keyword", 2D) = "white" {}
        _MainTex ("Fallback", 2D) = "white" {}
    }
    SubShader
    {
        Pass
        {
            CGPROGRAM
            #pragma target 4.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile __ ALTO_RESOURCE_GLOBAL
            #include "UnityCG.cginc"
            #if defined(ALTO_RESOURCE_OPTIONAL_PACKAGE)
            #include "ALTO_Uninstalled_Optional_Package.cginc"
            #endif
            float _Gate;
            Texture2D _ALTODead, _ALTOConditional, _ALTOLoad, _ALTODimensions, _ALTOSampler, _ALTOOther, _ALTOGlobal;
            SamplerState sampler_ALTOConditional, sampler_ALTOSampler;
            float4 _ALTOSize_TexelSize, _ALTOTransform_ST;
            float4 vert(float4 vertex : POSITION) : SV_POSITION { return UnityObjectToClipPos(vertex); }
            float4 frag(float4 position : SV_POSITION) : SV_Target
            {
                uint width, height;
                _ALTODimensions.GetDimensions(width, height);
                float4 color = _ALTOLoad.Load(int3(0, 0, 0)) + _ALTOOther.Sample(sampler_ALTOSampler, float2(0.2, 0.3));
                color += _ALTOSize_TexelSize + _ALTOTransform_ST + float4(width, height, 0, 0);
                if (_Gate > 0)
                {
                    color += _ALTOConditional.Sample(sampler_ALTOConditional, float2(0.2, 0.3));
                    color += _ALTOSampler.Sample(sampler_ALTOSampler, float2(0.2, 0.3));
                }
                #if defined(ALTO_RESOURCE_GLOBAL)
                color += _ALTOGlobal.Load(int3(0, 0, 0));
                #endif
                return color;
            }
            ENDCG
        }
    }
    Fallback Off
}
