using Klak.Spout;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace VMCSpout
{
    public static class VMCSpoutStatic
    {
        public static readonly int AvatarLayer = 3;
        public static readonly int UILayer = 5;
        public static readonly int MirrorLayer = 18;
        public static Dictionary<string, Shader> shaders = new Dictionary<string, Shader>();

        // KlakSpout は送信用の内部バッファを公開しておらず、OnDisable で破棄する。
        private static readonly FieldInfo SenderBuffer = typeof(SpoutSender).GetField(
            "_buffer", BindingFlags.Instance | BindingFlags.NonPublic);

        internal static void DetachOutput(Camera camera, SpoutSender sender)
        {
            // 他のカメラや Mod が使用中の描画先は変更しない。
            var active = RenderTexture.active;
            if (active != null)
            {
                var buffer = sender != null ? SenderBuffer?.GetValue(sender) as RenderTexture : null;
                if (active == buffer || (camera != null && active == camera.targetTexture) ||
                    (sender != null && active == sender.sourceTexture))
                    RenderTexture.active = null;
            }

            if (camera != null)
                camera.targetTexture = null;

            if (sender != null)
            {
                sender.sourceTexture = null;
                sender.enabled = false;
            }
        }
    }
}
