using System.Collections.Generic;
using System.Linq;
using System.IO;
using UnityEngine;
using UnityEngine.UI;
using VMC;
using VMCMod;
using Klak.Spout;
using System.Reflection;
using Newtonsoft.Json;
using System;

namespace VMCSpout
{
    [VMCPlugin(
    Name: "VMC Spout",
    Version: "0.3.1",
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

        private VMCSpoutSetting _settings = new VMCSpoutSetting();
        private Camera _currentCamera;

        private GameObject _spoutRoot = null;

        private bool _displayCamCube = false;
        private List<GameObject> _cameraCubes = new List<GameObject>();

        private ScaleSync _thisScaleObject = null;
        private GameObject _syncObject = null;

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
            if (_currentCamera && _mainCamSpoutCamera != null)
            {
                _mainCamSpoutCamera.fieldOfView = _currentCamera.fieldOfView;
                _mainCamSpoutCamera.transform.localPosition = _currentCamera.transform.localPosition;
                _mainCamSpoutCamera.transform.localRotation = _currentCamera.transform.localRotation;
            }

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

                if (_spoutRoot != null)
                {
                    var additionalCameras = _spoutRoot.GetComponentsInChildren<AdditionalCamera>(true);
                    foreach (var additionalCamera in additionalCameras)
                    {
                        if (additionalCamera == null) continue;

                        if (additionalCamera.spoutSender != null)
                        {
                            additionalCamera.spoutSender.enabled = false;
                            additionalCamera.spoutSender.sourceTexture = null;
                        }

                        if (additionalCamera.addCamera != null)
                            additionalCamera.addCamera.targetTexture = null;
                    }
                }

                if (_spoutSender != null)
                {
                    _spoutSender.enabled = false;
                    _spoutSender.sourceTexture = null;
                    Destroy(_spoutSender);
                    _spoutSender = null;
                }

                if (_mainCamSpoutCamera != null)
                {
                    _mainCamSpoutCamera.targetTexture = null;
                    SafeDestroy(_mainCamSpoutCamera.gameObject);
                    _mainCamSpoutCamera = null;
                }

                if (_mainCamRenderTexture != null)
                {
                    if (RenderTexture.active == _mainCamRenderTexture)
                        RenderTexture.active = null;

                    _mainCamRenderTexture.Release();
                    Destroy(_mainCamRenderTexture);
                    _mainCamRenderTexture = null;
                }

                if (_spoutRoot != null)
                {
                    SafeDestroy(_spoutRoot);
                    _spoutRoot = null;
                }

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

                _cameraCubes.Clear();
                _currentCamera = null;
                _thisScaleObject = null;
                _syncObject = null;
                _hipsObject = null;
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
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

            if (_syncObject == null)
                _syncObject = GameObject.Find("AvatarSelfScaling");
            else
            {
                var sync = _syncObject.GetComponent("SelfScaling");
                if (sync != null && _thisScaleObject != null)
                {
                    FieldInfo info = sync.GetType().GetField("AvatarSelfScaling", BindingFlags.Public | BindingFlags.Instance);
                    if (info == null)
                        return;

                    var result = (bool)info.GetValue(sync);
                    if(result == _thisScaleObject.IsSync)
                    {
                        Debug.Log("Change Sync");
                        if(_thisScaleObject != null)        
                            _thisScaleObject.IsSync = !result;
                    }
                }

            }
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
                    _mirrorObject.layer = VMCSpoutStatic.AvatarLayer;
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
            if(_currentCamera == null || _currentCamera.gameObject.GetComponent<Camera>() == null)
                return;

            if (_mainCamRenderTexture == null || _mainCamRenderTexture.width != _settings.MainCamOutputWidth || _mainCamRenderTexture.height != _settings.MainCamOutputHeight)
            {
                if (_mainCamRenderTexture != null)
                {
                    _mainCamRenderTexture.Release();
                    Destroy(_mainCamRenderTexture);
                    _mainCamRenderTexture = null;
                }

                _mainCamRenderTexture = new RenderTexture(_settings.MainCamOutputWidth, _settings.MainCamOutputHeight, 24)
                {
                    useMipMap = false,
                    anisoLevel = 1,
                    useDynamicScale = false,
                    enableRandomWrite = true
                };
            }
            if (_spoutRoot != null)
                DestroyImmediate(_spoutRoot);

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

            string complist = "Spout Camera Main :";
            Component[] components = _mainCamSpoutCamera.GetComponents<Component>();
            foreach (var component in components)
                complist = complist + ", " + component.GetType().Name;
             Debug.Log(complist);

            _mainCamSpoutCamera.transform.SetParent(_spoutRoot.transform);
            _mainCamSpoutCamera.transform.localPosition = Vector3.zero;
            _mainCamSpoutCamera.transform.localRotation = Quaternion.identity;
            _mainCamSpoutCamera.tag = "Untagged";

            _mainCamSpoutCamera.clearFlags = CameraClearFlags.SolidColor;
            _mainCamSpoutCamera.backgroundColor = new Color(0, 0, 0, 0);
            _mainCamSpoutCamera.cullingMask = 1 << VMCSpoutStatic.AvatarLayer;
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

            _cameraCubes.Clear();
            foreach (CameraSetting cs in _settings.AdditionalCameras)
            {
                var spCamera = Instantiate(_currentCamera);
                DestroyImmediate(spCamera.GetComponent("AudioListener"));
                DestroyImmediate(spCamera.GetComponent("CameraFollower"));
                DestroyImmediate(spCamera.GetComponent("CameraMirror"));
                DestroyImmediate(spCamera.GetComponent("VirtualCamera"));

                spCamera.Reset();

                string complist2 = "Spout Camera " + cs.SpoutName + " :";
                Component[] components2 = _mainCamSpoutCamera.GetComponents<Component>();
                foreach (var component in components2)
                    complist2 = complist2 + ", " + component.GetType().Name;
                Debug.Log(complist2);


                spCamera.transform.SetParent(_spoutRoot.transform);
                spCamera.transform.position = _currentCamera.transform.position;
                spCamera.transform.rotation = _currentCamera.transform.rotation;
                spCamera.tag = "Untagged";

                spCamera.clearFlags = CameraClearFlags.SolidColor;
                spCamera.backgroundColor = new Color(0, 0, 0, 0);
                spCamera.cullingMask = 1 << VMCSpoutStatic.AvatarLayer;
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
