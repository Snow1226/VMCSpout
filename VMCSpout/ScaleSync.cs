using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace VMCSpout
{
    public class ScaleSync : MonoBehaviour
    {
        public Transform TargetTransform;
        public bool IsSync = true;

        internal void ApplyScale()
        {
            if (!TargetTransform)
                return;

            var position = TargetTransform.position;
            var rotation = TargetTransform.rotation;
            var scale = TargetTransform.localScale;
            if (!IsSync)
            {
                if (scale.x == 0f || scale.y == 0f || scale.z == 0f)
                    return;
                position = new Vector3(position.x / scale.x, position.y / scale.y, position.z / scale.z);
                scale = Vector3.one;
            }

            // Avoid marking every child camera dirty when calibration is unchanged.
            var root = transform;
            if (!root.position.Equals(position) || !root.rotation.Equals(rotation))
                root.SetPositionAndRotation(position, rotation);
            if (!root.localScale.Equals(scale))
                root.localScale = scale;
        }
    }
}
