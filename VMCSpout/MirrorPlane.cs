using UnityEngine;
using System.Collections.Generic;

namespace VMCSpout
{
    public class MirrorPlane : MonoBehaviour
    {
        public LayerMask reflectLayers = 1 <<VMCSpoutStatic.AvatarLayer; // 反射に映すレイヤー
        public int textureSize = 512;        // 反射テクスチャの解像度
        public float clipPlaneOffset = 0f;  // クリップ面だけを鏡面からずらす距離

        private Dictionary<Camera, RenderTexture> _reflectionTextures = new Dictionary<Camera, RenderTexture>();
        private Camera _reflectionCamera;
        private Renderer _renderer;
        private static readonly int ReflectivityId = Shader.PropertyToID("_Reflectivity");
        private static readonly int ReflectionTexId = Shader.PropertyToID("_ReflectionTex");
        private static bool _insideRendering = false;
        private readonly List<Camera> _removedCameras = new List<Camera>();
        private int _lastCleanupFrame = -1;

        // Main and Spout cameras can share a view. Never reuse across frames or stereo eyes with different matrices.
        private struct ReflectionView
        {
            public Matrix4x4 View, Projection;
            public RenderTexture Texture;
        }
        private readonly List<ReflectionView> _views = new List<ReflectionView>(8);
        public float reflectivity = 0.5f; //反射強度（0.0～1.0）

        // カメラがこのオブジェクトを描画する直前に呼ばれる（カメラごとに実行される）
        public void OnWillRenderObject()
        {
            if (_insideRendering || !enabled)
                return;
            if (!_renderer)
                _renderer = GetComponent<Renderer>();
            if (!_renderer || !_renderer.enabled)
                return;
            var material = _renderer.sharedMaterial;
            if (!material)
                return;

            Camera cam = Camera.current;
            if (!cam)
                return;

            RemoveInvalidReflectionTextures();
            material.SetFloat(ReflectivityId, reflectivity);
            if (reflectivity <= 0f)
                return;

            _insideRendering = true;
            try
            {
                CreateReflectionCamera(cam);

                Vector3 pos = transform.position;
                Vector3 normal = transform.up;

                UpdateCameraModes(cam, _reflectionCamera);

                // 鏡面上で実像と鏡像が一致するよう、反射の基準は常に実際の鏡面にする。
                float d = -Vector3.Dot(normal, pos);
                Vector4 reflectionPlane = new Vector4(normal.x, normal.y, normal.z, d);

                Matrix4x4 reflection = Matrix4x4.zero;
                CalculateReflectionMatrix(ref reflection, reflectionPlane);

                var view = cam.worldToCameraMatrix * reflection;
                _reflectionCamera.worldToCameraMatrix = view;

                Vector4 clipPlane = CameraSpacePlane(_reflectionCamera, pos, normal, 1.0f);
                var projection = cam.CalculateObliqueMatrix(clipPlane);
                foreach (var cached in _views)
                {
                    if (cached.View.Equals(view) && cached.Projection.Equals(projection) &&
                        cached.Texture != null && cached.Texture.width == textureSize && cached.Texture.IsCreated())
                    {
                        material.SetTexture(ReflectionTexId, cached.Texture);
                        return;
                    }
                }

                var reflectionTexture = GetReflectionTexture(cam);
                _reflectionCamera.projectionMatrix = projection;

                _reflectionCamera.cullingMask = 1 << VMCSpoutStatic.AvatarLayer; // 反射対象のレイヤーのみ描画
                for (int i = _views.Count - 1; i >= 0; i--)
                    if (_views[i].Texture == reflectionTexture)
                        _views.RemoveAt(i);
                _reflectionCamera.targetTexture = reflectionTexture;

                RenderReflection();
                _views.Add(new ReflectionView { View = view, Projection = projection, Texture = reflectionTexture });

                // マテリアルに現在のカメラ用の反射テクスチャをセット
                material.SetTexture(ReflectionTexId, reflectionTexture);
            }
            finally
            {
                _insideRendering = false;
            }
        }

        private void RenderReflection()
        {
            // 親カメラの描画中に反射カメラがシャドウマップを再描画するのを避ける。
            // どちらもグローバル設定なので、同期描画の間だけ変更する。
            var shadows = QualitySettings.shadows;
            bool invertCulling = GL.invertCulling;
            try
            {
                if (shadows != ShadowQuality.Disable)
                    QualitySettings.shadows = ShadowQuality.Disable;
                GL.invertCulling = !invertCulling;
                _reflectionCamera.Render();
            }
            finally
            {
                GL.invertCulling = invertCulling;
                if (shadows != ShadowQuality.Disable)
                    QualitySettings.shadows = shadows;
            }
        }

        private RenderTexture GetReflectionTexture(Camera cam)
        {
            if (!_reflectionTextures.TryGetValue(cam, out RenderTexture rt) || rt == null || rt.width != textureSize || rt.height != textureSize)
            {
                ReleaseReflectionTexture(rt);

                rt = new RenderTexture(textureSize, textureSize, 16);
                rt.name = "__MirrorReflection_" + cam.GetInstanceID();
                rt.hideFlags = HideFlags.DontSave;
                _reflectionTextures[cam] = rt;
            }
            return rt;
        }

        private void RemoveInvalidReflectionTextures()
        {
            if (_lastCleanupFrame == Time.frameCount)
                return;

            _lastCleanupFrame = Time.frameCount;
            _views.Clear();
            _removedCameras.Clear();
            foreach (var pair in _reflectionTextures)
            {
                if (pair.Key == null || pair.Value == null)
                {
                    ReleaseReflectionTexture(pair.Value);
                    _removedCameras.Add(pair.Key);
                }
            }

            foreach (var cam in _removedCameras)
                _reflectionTextures.Remove(cam);
        }

        private void CreateReflectionCamera(Camera src)
        {
            if (_reflectionCamera == null)
            {
                GameObject go = new GameObject("Mirror Reflection Camera", typeof(Camera));
                _reflectionCamera = go.GetComponent<Camera>();
                _reflectionCamera.enabled = false;
                go.hideFlags = HideFlags.HideAndDontSave;
            }
        }

        private void UpdateCameraModes(Camera src, Camera dest)
        {
            if (dest == null) return;
            // 反射対象以外は透過させるため、反射カメラ背景は常に透明でクリア
            dest.clearFlags = CameraClearFlags.SolidColor;
            dest.backgroundColor = new Color(0f, 0f, 0f, 0f);
            dest.farClipPlane = src.farClipPlane;
            dest.nearClipPlane = src.nearClipPlane;
            dest.orthographic = src.orthographic;
            dest.fieldOfView = src.fieldOfView;
            dest.aspect = src.aspect;
            dest.orthographicSize = src.orthographicSize;
        }

        private Vector4 CameraSpacePlane(Camera cam, Vector3 pos, Vector3 normal, float sideSign)
        {
            Vector3 offsetPos = pos + normal * clipPlaneOffset;
            Matrix4x4 m = cam.worldToCameraMatrix;
            Vector3 cpos = m.MultiplyPoint(offsetPos);
            Vector3 cnormal = m.MultiplyVector(normal).normalized * sideSign;
            return new Vector4(cnormal.x, cnormal.y, cnormal.z, -Vector3.Dot(cpos, cnormal));
        }

        private static void CalculateReflectionMatrix(ref Matrix4x4 reflectionMat, Vector4 plane)
        {
            reflectionMat.m00 = (1F - 2F * plane[0] * plane[0]);
            reflectionMat.m01 = (-2F * plane[0] * plane[1]);
            reflectionMat.m02 = (-2F * plane[0] * plane[2]);
            reflectionMat.m03 = (-2F * plane[3] * plane[0]);

            reflectionMat.m10 = (-2F * plane[1] * plane[0]);
            reflectionMat.m11 = (1F - 2F * plane[1] * plane[1]);
            reflectionMat.m12 = (-2F * plane[1] * plane[2]);
            reflectionMat.m13 = (-2F * plane[3] * plane[1]);

            reflectionMat.m20 = (-2F * plane[2] * plane[0]);
            reflectionMat.m21 = (-2F * plane[2] * plane[1]);
            reflectionMat.m22 = (1F - 2F * plane[2] * plane[2]);
            reflectionMat.m23 = (-2F * plane[3] * plane[2]);

            reflectionMat.m30 = 0F;
            reflectionMat.m31 = 0F;
            reflectionMat.m32 = 0F;
            reflectionMat.m33 = 1F;
        }

        private void ReleaseReflectionTexture(RenderTexture rt)
        {
            if (rt == null)
                return;

            if (_reflectionCamera != null && _reflectionCamera.targetTexture == rt)
                _reflectionCamera.targetTexture = null;
            if (RenderTexture.active == rt)
                RenderTexture.active = null;

            rt.Release();
            SafeDestroy(rt);
        }

        private void ReleaseResources()
        {
            foreach (var rt in _reflectionTextures.Values)
                ReleaseReflectionTexture(rt);
            _reflectionTextures.Clear();
            _views.Clear();

            if (_reflectionCamera != null)
            {
                SafeDestroy(_reflectionCamera.gameObject);
                _reflectionCamera = null;
            }
        }

        private static void SafeDestroy(Object obj)
        {
            if (obj == null)
                return;

            if (Application.isPlaying)
                Destroy(obj);
            else
                DestroyImmediate(obj);
        }

        private void OnDisable()
        {
            ReleaseResources();
        }

        private void OnDestroy()
        {
            ReleaseResources();
        }
    }
}
