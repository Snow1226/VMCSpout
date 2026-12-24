using System.Collections.Generic;
using System.Linq;
using System.IO;
using UnityEngine;
using UnityEngine.UI;
using VMC;
using VMCMod;
using Klak.Spout;
using Valve.VR;
using System.Reflection;
using Newtonsoft.Json;
using System;

namespace VMCSpout
{
    extern alias VmcRuntime;

    [VMCPlugin(
    Name: "VMC Spout",
    Version: "0.5.0",
    Author: "snow",
    Description: "Spout2 sender for VMC",
    AuthorURL: "https://twitter.com/snow_mil",
    PluginURL: "https://github.com/Snow1226")]

    public class VMCSpout : MonoBehaviour
    {
        private SpoutSender _spoutSender = null;
        [SerializeField] private SpoutResources _spoutResources = null;

        private RenderTexture _mainCamRenderTexture;
        private Camera _mainCamSpoutCamera;
        private sealed class HmdView
        {
            public Camera Camera;
            public RenderTexture Texture;
            public Texture2D PoseStrip;
            public readonly Color32[] PosePixels = new Color32[80];
            public UnityEngine.Rendering.CommandBuffer Copy;
            public Vector3 Position;
            public Quaternion Rotation;
        }

        private readonly HmdView _left = new HmdView();
        private readonly HmdView _right = new HmdView();
        private GameObject _hmdRoot;
        private AudioListener _hmdListener;
        private readonly List<AudioListener> _suspendedListeners = new List<AudioListener>();
        private float? _previousVolume;
        private RenderTexture _stereoTexture;
        private SpoutSender _hmdSpoutSender;
        private readonly TrackedDevicePose_t[] _headPose = new TrackedDevicePose_t[1];
        private float _displayPeriod;
        private float _vsyncToPhotons;
        private float _nextHmdSearch;
        private float _nextEyeRefresh;
        private const string HmdSpoutName = "VMCSpoutHMD";
        private static readonly int AvatarAndMirrorMask =
            (1 << VMCSpoutStatic.AvatarLayer) | (1 << VMCSpoutStatic.MirrorLayer);
        private bool _hmdNameValid;

        private VMCSpoutSetting _settings = new VMCSpoutSetting();
        private Camera _currentCamera;

        private GameObject _spoutRoot = null;

        private bool _displayCamCube = false;
        private List<GameObject> _cameraCubes = new List<GameObject>();

        private ScaleSync _thisScaleObject = null;
        private Component _selfScaling;
        private FieldInfo _scalingField;
        private float _nextScalingSearch;

        private GameObject _hipsObject = null;

        private GameObject _mirrorObject;
        private Material _mirrorMaterial;
        private bool _isReleasing = false;

        private void Awake()
        {
            VMCEvents.OnModelLoaded += OnModelLoaded;
            VMCEvents.OnCameraChanged += OnCameraChanged;
            LoadSetting();
        }

        private void Start()
        {
            AssetBundle assetBundle = AssetBundle.LoadFromStream(Assembly.GetExecutingAssembly().GetManifestResourceStream("VMCSpout.Resources.shader"));
            VMCSpoutStatic.shaders = assetBundle.LoadAllAssets<Shader>().ToDictionary(x => x.name);
            assetBundle.Unload(false);

            _spoutResources = SpoutResources.CreateInstance<SpoutResources>();
            _spoutResources.blitShader = VMCSpoutStatic.shaders["Hidden/Klak/Spout/Blit"];
        }

        private void LateUpdate()
        {
            // Apply the current AvatarSelfScaling setting before positioning any cameras.
            if (_thisScaleObject != null)
                _thisScaleObject.ApplyScale();

            if (_currentCamera && _mainCamSpoutCamera != null)
            {
                var source = _currentCamera.transform;
                var target = _mainCamSpoutCamera.transform;
                if (_mainCamSpoutCamera.fieldOfView != _currentCamera.fieldOfView)
                    _mainCamSpoutCamera.fieldOfView = _currentCamera.fieldOfView;
                if (!target.localPosition.Equals(source.localPosition))
                    target.localPosition = source.localPosition;
                if (!target.localRotation.Equals(source.localRotation))
                    target.localRotation = source.localRotation;
            }

            UpdateHmdCamera();
        }

        private void UpdateHmdCamera()
        {
            if (!_settings.UseHmdCamera || !_hmdNameValid || _mainCamSpoutCamera == null ||
                _spoutResources == null || Time.unscaledTime < _nextHmdSearch)
                return;

            var manager = VmcRuntime::VMC.TrackingPointManager.Instance;
            var point = manager != null && manager.isActiveAndEnabled
                ? manager.GetHmdTrackingPoint() : null;
            var hmd = point?.TargetTransform;
            if (hmd == null || !hmd.gameObject.activeInHierarchy ||
                (point.TrackingWatcher != null && !point.TrackingWatcher.ok))
            {
                StopHmdOutput();
                _nextHmdSearch = Time.unscaledTime + 0.5f;
                return;
            }

            if (_hmdRoot == null || !_hmdRoot.activeSelf || Time.unscaledTime >= _nextEyeRefresh)
            {
                if (!TryRefreshStereo())
                {
                    StopHmdOutput();
                    _nextHmdSearch = Time.unscaledTime + 0.5f;
                    return;
                }
                _nextEyeRefresh = Time.unscaledTime + 0.5f;
            }

            GetHeadPose(hmd, out var position, out var rotation);
            // The listener follows the head without either eye's offset or cant.
            SetTrackedPose(_hmdListener.transform, hmd.parent, position, rotation);
            UpdateEyePose(_left, hmd, position, rotation);
            UpdateEyePose(_right, hmd, position, rotation);
            if (!_hmdRoot.activeSelf)
            {
                _left.Camera.targetTexture = _left.Texture;
                _right.Camera.targetTexture = _right.Texture;
                _hmdSpoutSender.sourceTexture = _stereoTexture;
                StartHmdAudio();
                _hmdSpoutSender.enabled = true;
                _hmdRoot.SetActive(true);
            }
        }

        private void RefreshDisplayTiming(CVRSystem vr)
        {
            const uint index = OpenVR.k_unTrackedDeviceIndex_Hmd;
            var error = ETrackedPropertyError.TrackedProp_Success;
            float hz = vr.GetFloatTrackedDeviceProperty(index,
                ETrackedDeviceProperty.Prop_DisplayFrequency_Float, ref error);
            _displayPeriod = error == ETrackedPropertyError.TrackedProp_Success && hz > 0f ? 1f / hz : 0f;
            float delay = vr.GetFloatTrackedDeviceProperty(index,
                ETrackedDeviceProperty.Prop_SecondsFromVsyncToPhotons_Float, ref error);
            _vsyncToPhotons = error == ETrackedPropertyError.TrackedProp_Success && delay >= 0f ? delay : 0f;
        }

        private float PredictionSeconds(CVRSystem vr)
        {
            if (!_settings.HmdPrediction)
                return 0f;
            float elapsed = 0f;
            ulong frame = 0;
            float remaining = _displayPeriod;
            if (_displayPeriod > 0f && vr.GetTimeSinceLastVsync(ref elapsed, ref frame) &&
                elapsed >= 0f && elapsed < _displayPeriod)
                remaining -= elapsed;
            return Mathf.Clamp(remaining + _vsyncToPhotons, 0f, 0.1f);
        }

        private bool ReadHeadPose(CVRSystem vr, float seconds)
        {
            vr.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, seconds, _headPose);
            var pose = _headPose[0];
            return pose.bDeviceIsConnected && pose.bPoseIsValid && pose.eTrackingResult == ETrackingResult.Running_OK;
        }

        private void GetHeadPose(Transform hmd, out Vector3 position, out Quaternion rotation)
        {
            var vr = OpenVR.System;
            if (vr != null)
            {
                float seconds = PredictionSeconds(vr);
                if (ReadHeadPose(vr, seconds) || (seconds > 0f && ReadHeadPose(vr, 0f)))
                {
                    var m = _headPose[0].mDeviceToAbsoluteTracking;
                    position = new Vector3(m.m3, m.m7, -m.m11);
                    rotation = Quaternion.LookRotation(new Vector3(-m.m2, -m.m6, m.m10),
                        new Vector3(m.m1, m.m5, -m.m9));
                    return;
                }
            }
            position = hmd.localPosition;
            rotation = hmd.localRotation;
        }

        private static void WritePoseWord(Color32[] pixels, int start, int word)
        {
            for (int bit = 0; bit < 16; bit++)
            {
                byte value = (byte)(((word >> bit) & 1) * 255);
                pixels[start + bit] = new Color32(value, value, value, 0);
            }
        }

        private static void WriteEyeRotation(HmdView view, Quaternion rotation)
        {
            if (view.PoseStrip == null)
                return;
            // In-band metadata cannot get ahead of or lag behind the shared image.
            WritePoseWord(view.PosePixels, 0, 0xA6D3);
            for (int i = 0; i < 4; i++)
                WritePoseWord(view.PosePixels, 16 * (i + 1),
                    Mathf.RoundToInt(Mathf.Clamp01(rotation[i] * 0.5f + 0.5f) * 65535f));
            view.PoseStrip.SetPixels32(view.PosePixels);
            view.PoseStrip.Apply(false, false);
        }

        private void UpdateEyePose(HmdView view, Transform hmd, Vector3 position, Quaternion rotation)
        {
            WriteEyeRotation(view, rotation * view.Rotation);
            // VMC stores standing-space poses under the calibrated tracking parent.
            // Replace only the local head pose, never mutate the avatar's tracking point.
            var localEye = position + rotation * Vector3.Scale(hmd.localScale, view.Position);
            SetTrackedPose(view.Camera.transform, hmd.parent, localEye, rotation * view.Rotation);
        }

        private void SetTrackedPose(Transform target, Transform parent, Vector3 position, Quaternion rotation)
        {
            var worldPosition = parent != null ? parent.TransformPoint(position) : position;
            var worldRotation = parent != null ? parent.rotation * rotation : rotation;
            var trackerRoot = _thisScaleObject != null ? _thisScaleObject.TargetTransform : null;
            if (trackerRoot != null)
            {
                // Express the complete eye pose in tracker space so ScaleSync applies
                // the same correction to the head position and the eye offset.
                target.localPosition = trackerRoot.InverseTransformPoint(worldPosition);
                target.localRotation = Quaternion.Inverse(trackerRoot.rotation) * worldRotation;
            }
            else
            {
                target.SetPositionAndRotation(worldPosition, worldRotation);
            }
        }

        private void StartHmdAudio()
        {
            if (_previousVolume.HasValue) return;
            _previousVolume = AudioListener.volume;
            foreach (var listener in FindObjectsOfType<AudioListener>())
            {
                if (!listener.isActiveAndEnabled || listener == _hmdListener) continue;
                _suspendedListeners.Add(listener);
                listener.enabled = false;
            }
            AudioListener.volume = Mathf.Clamp01(_settings.HmdAudioVolume);
        }

        private void StopHmdOutput()
        {
            if (_hmdRoot != null && _hmdRoot.activeSelf)
            {
                VMCSpoutStatic.DetachOutput(_left.Camera, _hmdSpoutSender);
                VMCSpoutStatic.DetachOutput(_right.Camera, null);
                _hmdRoot.SetActive(false);
            }
            if (!_previousVolume.HasValue) return;
            AudioListener.volume = _previousVolume.Value;
            _previousVolume = null;
            foreach (var listener in _suspendedListeners)
                if (listener != null) listener.enabled = true;
            _suspendedListeners.Clear();
        }

        private bool TryRefreshStereo()
        {
            var vr = OpenVR.System;
            if (vr == null || !vr.IsTrackedDeviceConnected(OpenVR.k_unTrackedDeviceIndex_Hmd))
                return false;

            RefreshDisplayTiming(vr);
            uint width = 0, height = 0;
            vr.GetRecommendedRenderTargetSize(ref width, ref height);
            uint scale = (uint)Mathf.Clamp(_settings.HmdResolutionPercent, 50, 100);
            width = width * scale / 100;
            height = height * scale / 100;
            if (width == 0 || height == 0 || width > SystemInfo.maxTextureSize / 2 || height > SystemInfo.maxTextureSize)
                return false;

            if (_hmdRoot == null)
                CreateHmdCameras();

            float aspect = (float)width / height;
            if (!ConfigureEye(vr, EVREye.Eye_Left, _left, aspect) ||
                !ConfigureEye(vr, EVREye.Eye_Right, _right, aspect))
                return false;

            if (_stereoTexture == null || _stereoTexture.width != width * 2 || _stereoTexture.height != height)
            {
                StopHmdOutput();
                ReleaseHmdTextures();
                var descriptor = _mainCamRenderTexture.descriptor;
                descriptor.width = (int)width;
                descriptor.height = (int)height;
                descriptor.enableRandomWrite = false;
                descriptor.useDynamicScale = false;
                _left.Texture = new RenderTexture(descriptor);
                _right.Texture = new RenderTexture(descriptor);
                descriptor.width *= 2;
                descriptor.depthBufferBits = 0;
                _stereoTexture = new RenderTexture(descriptor);
                if (!_stereoTexture.Create() || !_left.Texture.Create() || !_right.Texture.Create())
                {
                    ReleaseHmdTextures();
                    return false;
                }
                AttachEyeCopy(_left, 0);
                AttachEyeCopy(_right, (int)width);
            }
            return true;
        }

        private void AttachEyeCopy(HmdView view, int offset)
        {
            // Each camera copies only its own render target into its half of the SBS frame.
            view.Copy = new UnityEngine.Rendering.CommandBuffer { name = "VMCSpoutHMD SBS" };
            view.Copy.CopyTexture(view.Texture, 0, 0, 0, 0, view.Texture.width, view.Texture.height,
                _stereoTexture, 0, 0, offset, 0);
            if (view.Texture.width >= view.PosePixels.Length)
            {
                view.PoseStrip = new Texture2D(view.PosePixels.Length, 1, _stereoTexture.graphicsFormat,
                    UnityEngine.Experimental.Rendering.TextureCreationFlags.None);
                view.Copy.CopyTexture(view.PoseStrip, 0, 0, 0, 0, view.PosePixels.Length, 1,
                    _stereoTexture, 0, 0, offset, 0);
            }
            view.Camera.AddCommandBuffer(UnityEngine.Rendering.CameraEvent.AfterEverything, view.Copy);
        }

        private bool ConfigureEye(CVRSystem vr, EVREye side, HmdView view, float aspect)
        {
            float far = _mainCamSpoutCamera.farClipPlane;
            float near = Mathf.Clamp(_settings.HmdNearClip, 0.01f, 1f);
            var p = vr.GetProjectionMatrix(side, near, far);
            var eye = vr.GetEyeToHeadTransform(side);
            if (!(p.m0 > 0 && p.m5 > 0 && eye.m10 > 0))
                return false;

            // OpenVR and Unity camera space both look down -Z. Keep Unity's depth
            // convention while copying the asymmetric horizontal and vertical projection.
            float verticalFov = (Mathf.Atan((1f + p.m6) / p.m5) +
                Mathf.Atan((1f - p.m6) / p.m5)) * Mathf.Rad2Deg;
            var projection = Matrix4x4.Perspective(verticalFov, aspect, near, far);
            projection.SetRow(0, new Vector4(p.m0, p.m1, p.m2, p.m3));
            projection.SetRow(1, new Vector4(p.m4, p.m5, p.m6, p.m7));

            // Convert the eye-to-head pose to Unity local coordinates (flip Z on both axes).
            view.Position = new Vector3(eye.m3, eye.m7, -eye.m11);
            view.Rotation = Quaternion.LookRotation(new Vector3(-eye.m2, -eye.m6, eye.m10),
                new Vector3(eye.m1, eye.m5, -eye.m9));

            view.Camera.nearClipPlane = near;
            view.Camera.aspect = aspect;
            view.Camera.fieldOfView = verticalFov;
            view.Camera.projectionMatrix = projection;
            return true;
        }

        private void CreateHmdCameras()
        {
            _hmdRoot = new GameObject("VMCSpoutHMD");
            _hmdRoot.SetActive(false);
            _hmdRoot.transform.SetParent(_spoutRoot.transform, false);
            var head = new GameObject("Head");
            head.transform.SetParent(_hmdRoot.transform, false);
            _hmdListener = head.AddComponent<AudioListener>();
            _left.Camera = CreateEyeCamera("Left");
            _right.Camera = CreateEyeCamera("Right");
            _hmdSpoutSender = _hmdRoot.AddComponent<SpoutSender>();
            _hmdSpoutSender.SetResources(_spoutResources);
            _hmdSpoutSender.spoutName = HmdSpoutName;
            _hmdSpoutSender.keepAlpha = true;
            _hmdSpoutSender.captureMethod = CaptureMethod.Texture;
        }

        private Camera CreateEyeCamera(string name)
        {
            var obj = new GameObject(name);
            obj.transform.SetParent(_hmdRoot.transform, false);
            var camera = obj.AddComponent<Camera>();
            camera.CopyFrom(_mainCamSpoutCamera);
            camera.cullingMask = AvatarAndMirrorMask | (1 << VMCSpoutStatic.UILayer);
            camera.targetTexture = null;
            camera.enabled = true;
            return camera;
        }

        private void OnDisable()
        {
            StopHmdOutput();
        }

        private void OnDestroy()
        {
            ReleaseResources();
        }

        private void OnApplicationQuit()
        {
            ReleaseResources();
        }

        private void ReleaseResources()
        {
            if (_isReleasing)
                return;

            _isReleasing = true;

            try
            {
                VMCEvents.OnModelLoaded -= OnModelLoaded;
                VMCEvents.OnCameraChanged -= OnCameraChanged;

                ReleaseCameras();
                ReleaseMainRenderTexture();

                if (_spoutResources != null)
                {
                    SafeDestroy(_spoutResources);
                    _spoutResources = null;
                }

                if(_mirrorObject != null)
                {
                    SafeDestroy(_mirrorObject);
                    _mirrorObject = null;
                }

                if (_mirrorMaterial != null)
                {
                    SafeDestroy(_mirrorMaterial);
                    _mirrorMaterial = null;
                }

                _currentCamera = null;
                _selfScaling = null;
                _scalingField = null;
                _hipsObject = null;
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
        }

        private static void ReleaseEyeTarget(HmdView view)
        {
            if (view.Copy != null)
            {
                if (view.Camera != null)
                    view.Camera.RemoveCommandBuffer(UnityEngine.Rendering.CameraEvent.AfterEverything, view.Copy);
                view.Copy.Release();
                view.Copy = null;
            }
            ReleaseTexture(ref view.Texture);
            SafeDestroy(view.PoseStrip);
            view.PoseStrip = null;
        }

        private static void ReleaseTexture(ref RenderTexture texture)
        {
            if (texture == null)
                return;
            if (RenderTexture.active == texture)
                RenderTexture.active = null;
            texture.Release();
            SafeDestroy(texture);
            texture = null;
        }

        private void ReleaseHmdTextures()
        {
            ReleaseEyeTarget(_left);
            ReleaseEyeTarget(_right);
            ReleaseTexture(ref _stereoTexture);
        }

        private void ReleaseCameras()
        {
            StopHmdOutput();
            ReleaseHmdTextures();
            _left.Camera = null;
            _right.Camera = null;
            _hmdRoot = null;
            _hmdListener = null;
            _hmdSpoutSender = null;
            _nextHmdSearch = 0f;
            VMCSpoutStatic.DetachOutput(_mainCamSpoutCamera, _spoutSender);
            if (_spoutRoot != null)
            {
                foreach (var camera in _spoutRoot.GetComponentsInChildren<AdditionalCamera>(true))
                {
                    if (camera != null)
                        VMCSpoutStatic.DetachOutput(camera.addCamera, camera.spoutSender);
                }

                // Destroy が実行されるまで旧カメラが画面に描画しないようにする。
                _spoutRoot.SetActive(false);
                SafeDestroy(_spoutRoot);
                _spoutRoot = null;
            }

            _mainCamSpoutCamera = null;
            _spoutSender = null;
            _thisScaleObject = null;
            _cameraCubes.Clear();
        }

        private void ReleaseMainRenderTexture()
        {
            if (_mainCamRenderTexture == null)
                return;

            if (RenderTexture.active == _mainCamRenderTexture)
                RenderTexture.active = null;

            _mainCamRenderTexture.Release();
            SafeDestroy(_mainCamRenderTexture);
            _mainCamRenderTexture = null;
        }

        private static void SafeDestroy(UnityEngine.Object obj)
        {
            if (obj == null)
                return;

            if (Application.isPlaying)
                Destroy(obj);
            else
                DestroyImmediate(obj);
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.C))
            {
                _displayCamCube = !_displayCamCube;
                foreach (var cube in _cameraCubes)
                    cube.GetComponent<MeshRenderer>().enabled = _displayCamCube;
            }

            if (_thisScaleObject == null)
                return;
            if (_selfScaling == null && Time.unscaledTime >= _nextScalingSearch)
            {
                _nextScalingSearch = Time.unscaledTime + 0.5f;
                var obj = GameObject.Find("AvatarSelfScaling");
                _selfScaling = obj != null ? obj.GetComponent("SelfScaling") : null;
                _scalingField = _selfScaling != null
                    ? _selfScaling.GetType().GetField("AvatarSelfScaling", BindingFlags.Public | BindingFlags.Instance)
                    : null;
            }
            _thisScaleObject.IsSync = !(_selfScaling != null && _selfScaling.gameObject.activeInHierarchy &&
                _scalingField?.GetValue(_selfScaling) is bool scaling && scaling);
        }

        private void LoadSetting()
        {
            string dllDirectory = Directory.GetParent(System.Reflection.Assembly.GetExecutingAssembly().Location).FullName;
            if (File.Exists(Path.Combine(dllDirectory, "VMCSpoutSetting.json")))
                _settings = JsonConvert.DeserializeObject<VMCSpoutSetting>(File.ReadAllText(Path.Combine(dllDirectory, "VMCSpoutSetting.json")));
            else
            {
                _settings = new VMCSpoutSetting();
                File.WriteAllText(Path.Combine(dllDirectory, "VMCSpoutSetting.json"), JsonConvert.SerializeObject(_settings, Formatting.Indented));
            }
        }

        [OnSetting]
        public void OnSetting()
        {
            Debug.Log("VMC Spout Setting Opened");
            var proc = new System.Diagnostics.Process();
            string dllDirectory = Directory.GetParent(System.Reflection.Assembly.GetExecutingAssembly().Location).FullName;

            proc.StartInfo.FileName = Path.Combine(dllDirectory, "VMCSpoutSettingWPF.exe");
            proc.Start();
            proc.WaitForExit();
            LoadSetting();
            SetupMirror();
            SpoutCameraInitialize();
        }

        private void SetupMirror()
        {
            if (_settings.UseMirror)
            {
                MirrorPlane mirror;
                if (_mirrorObject == null)
                {
                    _mirrorObject = GameObject.CreatePrimitive(PrimitiveType.Plane);
                    _mirrorMaterial = new Material(VMCSpoutStatic.shaders["Custom/MirrorPlane"]);
                    _mirrorObject.GetComponent<Renderer>().sharedMaterial = _mirrorMaterial;
                    _mirrorObject.layer = VMCSpoutStatic.MirrorLayer;
                    mirror = _mirrorObject.AddComponent<MirrorPlane>();
                    mirror.textureSize = _settings.MirrorResolution;
                    mirror.reflectivity = _settings.MirrorIntensity;
                }
                else
                {
                    mirror = _mirrorObject.GetComponent<MirrorPlane>();
                    mirror.textureSize = _settings.MirrorResolution;
                    mirror.reflectivity = _settings.MirrorIntensity;
                }
                _mirrorObject.transform.position = new Vector3(_settings.MirrorPositionX, _settings.MirrorPositionY, _settings.MirrorPositionZ);
                _mirrorObject.transform.rotation = Quaternion.Euler(0, _settings.MirrorRotationY, 0);
                _mirrorObject.transform.localScale = new Vector3(_settings.MirrorWidth / 10, 1, _settings.MirrorHeight / 10);
            }else if(_mirrorObject != null)
            {
                Destroy(_mirrorObject);
                _mirrorObject = null;
            }
        }

        private void OnModelLoaded(GameObject currentModel)
        {
            Renderer[] renderers = currentModel.GetComponentsInChildren<Renderer>(true);
            foreach (var renderer in renderers)
                renderer.gameObject.layer = VMCSpoutStatic.AvatarLayer;

            _hipsObject = currentModel.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Hips).gameObject;

            SetupMirror();

            SpoutCameraInitialize();
        }


        private void OnCameraChanged(Camera currentCamera)
        {
            if(_currentCamera == currentCamera)
                return;
            _currentCamera = currentCamera;
            SpoutCameraInitialize();
        }

        private void SpoutCameraInitialize()
        {
            ReleaseCameras();
            if(_currentCamera == null || _currentCamera.gameObject.GetComponent<Camera>() == null)
                return;

            if (_mainCamRenderTexture == null || _mainCamRenderTexture.width != _settings.MainCamOutputWidth || _mainCamRenderTexture.height != _settings.MainCamOutputHeight)
            {
                ReleaseMainRenderTexture();

                _mainCamRenderTexture = new RenderTexture(_settings.MainCamOutputWidth, _settings.MainCamOutputHeight, 24)
                {
                    useMipMap = false,
                    anisoLevel = 1,
                    useDynamicScale = false,
                    enableRandomWrite = true
                };
            }

            _spoutRoot = new GameObject("VMCSpoutAdditionalCameras");
            _spoutRoot.transform.position = Vector3.zero;
            _spoutRoot.transform.rotation = Quaternion.identity;
            _thisScaleObject = _spoutRoot.gameObject.AddComponent<ScaleSync>();
            var handTrackerRoot = GameObject.Find("HandTrackerRoot");
            _thisScaleObject.TargetTransform = handTrackerRoot != null ? handTrackerRoot.transform : null;

            _mainCamSpoutCamera = Instantiate(_currentCamera);
            DestroyImmediate(_mainCamSpoutCamera.GetComponent("AudioListener"));
            DestroyImmediate(_mainCamSpoutCamera.GetComponent("CameraFollower"));
            DestroyImmediate(_mainCamSpoutCamera.GetComponent("CameraMirror"));
            DestroyImmediate(_mainCamSpoutCamera.GetComponent("VirtualCamera"));

            _mainCamSpoutCamera.Reset();

            _mainCamSpoutCamera.transform.SetParent(_spoutRoot.transform);
            _mainCamSpoutCamera.transform.localPosition = Vector3.zero;
            _mainCamSpoutCamera.transform.localRotation = Quaternion.identity;
            _mainCamSpoutCamera.tag = "Untagged";

            _mainCamSpoutCamera.clearFlags = CameraClearFlags.SolidColor;
            _mainCamSpoutCamera.backgroundColor = new Color(0, 0, 0, 0);
            _mainCamSpoutCamera.cullingMask = AvatarAndMirrorMask;
            _mainCamSpoutCamera.stereoTargetEye = StereoTargetEyeMask.None;
            _mainCamSpoutCamera.depth = -1;
            _mainCamSpoutCamera.nearClipPlane = 0.01f;

            _mainCamSpoutCamera.targetTexture = _mainCamRenderTexture;

            _mainCamSpoutCamera.gameObject.SetActive(true);

            _spoutSender = _mainCamSpoutCamera.gameObject.AddComponent<SpoutSender>();

            _spoutSender.SetResources(_spoutResources);

            _spoutSender.spoutName = _settings.MainCamSpoutName;
            _spoutSender.keepAlpha = true;
            _spoutSender.captureMethod = CaptureMethod.Texture;

            _spoutSender.sourceTexture = _mainCamRenderTexture;

            _hmdNameValid = !string.Equals(HmdSpoutName, _settings.MainCamSpoutName, StringComparison.OrdinalIgnoreCase) &&
                !_settings.AdditionalCameras.Any(c => string.Equals(HmdSpoutName, c.SpoutName, StringComparison.OrdinalIgnoreCase));
            if (_settings.UseHmdCamera && !_hmdNameValid)
            {
                Debug.LogWarning($"VMC Spout: HMD output disabled. Rename the other camera using {HmdSpoutName}.");
            }

            foreach (CameraSetting cs in _settings.AdditionalCameras)
            {
                var spCamera = Instantiate(_currentCamera);
                DestroyImmediate(spCamera.GetComponent("AudioListener"));
                DestroyImmediate(spCamera.GetComponent("CameraFollower"));
                DestroyImmediate(spCamera.GetComponent("CameraMirror"));
                DestroyImmediate(spCamera.GetComponent("VirtualCamera"));

                spCamera.Reset();

                spCamera.transform.SetParent(_spoutRoot.transform);
                spCamera.transform.position = _currentCamera.transform.position;
                spCamera.transform.rotation = _currentCamera.transform.rotation;
                spCamera.tag = "Untagged";

                spCamera.clearFlags = CameraClearFlags.SolidColor;
                spCamera.backgroundColor = new Color(0, 0, 0, 0);
                spCamera.cullingMask = AvatarAndMirrorMask;
                spCamera.stereoTargetEye = StereoTargetEyeMask.None;
                spCamera.depth = -1;
                spCamera.nearClipPlane = 0.01f;

                var _cameraCube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                _cameraCube.transform.SetParent(spCamera.transform);
                _cameraCube.transform.localPosition = new Vector3(0, 0, -0.06f);
                _cameraCube.transform.localRotation = Quaternion.identity;
                _cameraCube.transform.localScale = new Vector3(0.1f, 0.1f, 0.1f);
                if (_displayCamCube)
                    _cameraCube.GetComponent<MeshRenderer>().enabled = true;
                else
                    _cameraCube.GetComponent<MeshRenderer>().enabled = false;
                _cameraCubes.Add(_cameraCube);

                var additionalCam = spCamera.gameObject.AddComponent<AdditionalCamera>();
                additionalCam.Initialize(cs, _spoutResources);
            }
        }
    }
}
