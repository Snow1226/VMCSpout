using Klak.Spout;
using Newtonsoft.Json;
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Threading;
using UnityEngine;

namespace VMCSpout
{
    public class AdditionalCamera : MonoBehaviour
    {
        private const string MemoryMapNamePrefix = "VMCSpout.Camera.";
        private const float ReopenIntervalSeconds = 0.5f;

        public Camera addCamera { get; set; }
        public SpoutSender spoutSender { get; set; }
        public RenderTexture renderTexture { get; set; }
        public CameraSetting setting { get; set; }

        private SpoutCameraData _cameraData;
        private GameObject _cubeObject;
        private Vector3 pos = Vector3.zero;
        private Quaternion rot = Quaternion.identity;
        private float fov = 60f;

        private Mutex cameraMutex;
        private MemoryMappedFile cameraDataMemoryMappedFile;
        private MemoryMappedViewAccessor cameraDataAccessor;
        private readonly CameraDataReader reader = new CameraDataReader();
        private string memoryMapName;
        private float nextOpenAttemptTime;

        public void Initialize(CameraSetting camSetting,SpoutResources spoutResources)
        {
            this.gameObject.SetActive(false);
            setting = camSetting;
            addCamera = this.gameObject.GetComponent<Camera>();
            memoryMapName = MemoryMapNamePrefix + setting.SpoutName;

            renderTexture = new RenderTexture(setting.OutputWidth, setting.OutputHeight, 24)
            {
                useMipMap = false,
                anisoLevel = 1,
                useDynamicScale = false,
                enableRandomWrite = true
            };
            ClearOutput();
            addCamera.targetTexture = renderTexture;

            spoutSender = this.gameObject.AddComponent<SpoutSender>();

            spoutSender.SetResources(spoutResources);

            spoutSender.spoutName = setting.SpoutName;
            spoutSender.keepAlpha = true;
            spoutSender.captureMethod = CaptureMethod.Texture;

            spoutSender.sourceTexture = renderTexture;

            _cubeObject = this.transform.GetComponentInChildren<MeshRenderer>(true).gameObject;

            addCamera.enabled = false;
            spoutSender.enabled = true;
            _cubeObject.SetActive(false);
            this.gameObject.SetActive(true);
        }

        private void LateUpdate()
        {
            if (!this.isActiveAndEnabled || addCamera == null)
                return;

            bool received = TryReadCameraData(out var snapshot);
            _cameraData = snapshot;
            if (!received || !_cameraData.CameraEnabled)
            {
                SetCameraActive(false);
                return;
            }

            if (_cameraData.Position == null || _cameraData.Position.Length < 3 || _cameraData.Rotation == null || _cameraData.Rotation.Length < 4) 
            {
                SetCameraActive(false);
                return;
            }

            pos.x = _cameraData.Position[0];
            pos.y = _cameraData.Position[1];
            pos.z = _cameraData.Position[2];
            rot.x = _cameraData.Rotation[0];
            rot.y = _cameraData.Rotation[1];
            rot.z = _cameraData.Rotation[2];
            rot.w = _cameraData.Rotation[3];
            fov = _cameraData.Fov;
            if (!IsValidFloat(pos.x) || !IsValidFloat(pos.y) || !IsValidFloat(pos.z)
                || !IsValidFloat(rot.x) || !IsValidFloat(rot.y) || !IsValidFloat(rot.z) || !IsValidFloat(rot.w)
                || !IsValidFloat(_cameraData.Fov))
            {
                SetCameraActive(false);
                return;
            }

            SetCameraActive(true);

            if (!transform.localPosition.Equals(pos))
                transform.localPosition = pos;
            if (!transform.localRotation.Equals(rot))
                transform.localRotation = rot;
            if (addCamera.fieldOfView != fov)
                addCamera.fieldOfView = fov;
        }

        private void SetCameraActive(bool active)
        {
            if (addCamera.enabled == active)
                return;
            addCamera.enabled = active;
            _cubeObject.SetActive(active);
            if (!active)
                ClearOutput();
        }

        private void ClearOutput()
        {
            var previous = RenderTexture.active;
            try
            {
                RenderTexture.active = renderTexture;
                GL.Clear(true, true, Color.clear);
            }
            finally
            {
                RenderTexture.active = previous;
            }
        }

        private bool TryReadCameraData(out SpoutCameraData cameraData)
        {
            cameraData = default(SpoutCameraData);

            if (cameraDataAccessor == null && !TryOpenMemoryMap())
            {
                return false;
            }

            try
            {
                try
                {
                    if (!cameraMutex.WaitOne(0))
                    {
                        // Keep the last pose and enabled state during a concurrent publish.
                        cameraData = _cameraData;
                        return true;
                    }
                }
                catch (AbandonedMutexException)
                {
                    // Ownership transferred to us. An interrupted write has zero length.
                }

                int offset, length;
                try
                {
                    reader.CopySnapshot(cameraDataAccessor, out offset, out length);
                }
                finally
                {
                    cameraMutex.ReleaseMutex();
                }
                return reader.TryDecode(offset, length, out cameraData);
            }
            catch (IOException)
            {
                ReleaseMemoryMap();
                return false;
            }
            catch (ObjectDisposedException)
            {
                ReleaseMemoryMap();
                return false;
            }
        }

        private bool TryOpenMemoryMap()
        {
            if (Time.unscaledTime < nextOpenAttemptTime)
            {
                return false;
            }

            ReleaseMemoryMap();

            try
            {
                cameraDataMemoryMappedFile = MemoryMappedFile.OpenExisting(memoryMapName, MemoryMappedFileRights.Read);
                cameraMutex = new Mutex(false, "VMCSpout.Mutex." + memoryMapName);
                cameraDataAccessor = cameraDataMemoryMappedFile.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                return true;
            }
            catch (FileNotFoundException)
            {
                nextOpenAttemptTime = Time.unscaledTime + ReopenIntervalSeconds;
                return false;
            }
        }

        private static bool IsValidFloat(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private void ReleaseMemoryMap()
        {
            cameraMutex?.Dispose();
            cameraMutex = null;
            if (cameraDataAccessor != null)
            {
                cameraDataAccessor.Dispose();
                cameraDataAccessor = null;
            }

            if (cameraDataMemoryMappedFile != null)
            {
                cameraDataMemoryMappedFile.Dispose();
                cameraDataMemoryMappedFile = null;
            }
        }

        private void OnDestroy()
        {
            ReleaseMemoryMap();

            nextOpenAttemptTime = 0f;
            memoryMapName = null;
            _cameraData = default(SpoutCameraData);

            VMCSpoutStatic.DetachOutput(addCamera, spoutSender);
            if (spoutSender != null)
            {
                Destroy(spoutSender);
                spoutSender = null;
            }
            addCamera = null;

            if(renderTexture != null)
            {
                if (RenderTexture.active == renderTexture)
                    RenderTexture.active = null;

                renderTexture.Release();
                Destroy(renderTexture);
                renderTexture = null;
            }

            _cubeObject = null;
        }
    }

    internal sealed class CameraDataReader
    {
        private byte[] buffer = new byte[512];
        private byte[] previous = new byte[512];
        private int previousLength;
        private SpoutCameraData cached;
        private bool valid;

        internal void CopySnapshot(MemoryMappedViewAccessor accessor, out int offset, out int length)
        {
            int capacity = checked((int)accessor.Capacity);
            int count = accessor.ReadArray(0, buffer, 0, Math.Min(512, capacity));
            length = count >= 4 ? BitConverter.ToInt32(buffer, 0) : 0;
            offset = 0;
            if (length > 0 && length <= capacity - 4)
            {
                offset = 4;
                if (length + offset > count)
                {
                    EnsureSize(length + offset);
                    accessor.ReadArray(count, buffer, count, length + offset - count);
                }
            }
            else
            {
                // Legacy senders write null-terminated UTF-8 without a length prefix.
                int start = 0;
                while ((length = Array.IndexOf(buffer, (byte)0, start, count - start)) < 0)
                {
                    if (count == capacity)
                    {
                        length = count;
                        break;
                    }
                    start = count;
                    int next = count + Math.Min(count, capacity - count);
                    EnsureSize(next);
                    count += accessor.ReadArray(start, buffer, start, next - start);
                }
            }

        }

        internal bool TryDecode(int offset, int length, out SpoutCameraData data)
        {
            data = default(SpoutCameraData);
            if (length == 0)
                return false;

            if (!MatchesPrevious(offset, length))
            {
                if (previous.Length < length)
                    previous = new byte[buffer.Length];
                Buffer.BlockCopy(buffer, offset, previous, 0, length);
                previousLength = length;
                valid = false;
                try
                {
                    var json = Encoding.UTF8.GetString(buffer, offset, length);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        cached = JsonConvert.DeserializeObject<SpoutCameraData>(json);
                        valid = true;
                    }
                }
                catch (JsonException)
                {
                    // A concurrent write may leave an incomplete frame. Retry on change.
                }
            }

            data = cached;
            return valid;
        }

        private void EnsureSize(int size)
        {
            if (buffer.Length < size)
                Array.Resize(ref buffer, size);
        }

        private bool MatchesPrevious(int offset, int length)
        {
            if (length != previousLength)
                return false;
            for (int i = 0; i < length; i++)
                if (buffer[offset + i] != previous[i])
                    return false;
            return true;
        }
    }

    public struct SpoutCameraData
    {
        public string DataVersion;
        public bool CameraEnabled;
        public string Name;
        public float Fov;
        public float[] Position;
        public float[] Rotation;
        public SpoutCameraData(bool cameraEnabled, string name, Vector3 pos, Quaternion rot, float fov)
        {
            this.DataVersion = string.Empty;
            this.CameraEnabled = cameraEnabled;
            this.Name = name;
            this.Position = new float[] { pos.x, pos.y, pos.z };
            this.Rotation = new float[] { rot.x, rot.y, rot.z, rot.w };
            this.Fov = fov;
        }
    }
}
