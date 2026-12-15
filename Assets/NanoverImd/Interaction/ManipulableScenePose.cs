using Cysharp.Threading.Tasks;
using Nanover.Core.Async;
using Nanover.Core.Math;
using Nanover.Frontend.Manipulation;
using Nanover.Frontend.XR;
using Nanover.Network.Multiplayer;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;

namespace NanoverImd.Interaction
{
    /// <summary>
    /// Provides the ability to move the simulation scene, but preventing this
    /// if multiplayer is active and the user does not have a lock on the
    /// scene.
    /// </summary>
    public class ManipulableScenePose
    {
        private const float MinScale = 0.01f;
        private const float MaxScale = 10f;
        private const float MaxOffset = 10f;

        private readonly Transform simulationTransform;
        private readonly ManipulableTransform manipulable;
        private readonly MultiplayerSession multiplayer;
        private readonly PhysicallyCalibratedSpace calibratedSpace;

        private readonly HashSet<IActiveManipulation> manipulations
            = new HashSet<IActiveManipulation>();

        public bool CurrentlyEditingScene => manipulations.Any();

        public ManipulableScenePose(Transform simulationTransform,
                                    MultiplayerSession multiplayer,
                                    PhysicallyCalibratedSpace calibratedSpace)
        {
            this.simulationTransform = simulationTransform;
            this.multiplayer = multiplayer;
            this.calibratedSpace = calibratedSpace;
            manipulable = new ManipulableTransform(simulationTransform);
            this.multiplayer.SimulationPose.LockRejected += SimulationPoseLockRejected;
            this.multiplayer.SimulationPose.RemoteValueChanged +=
                RemoteSimulationPoseChanged;

            calibratedSpace.CalibrationChanged += RemoteSimulationPoseChanged;

            Update().Forget();

            async UniTask Update()
            {
                while (true)
                {
                    if (CurrentlyEditingScene && multiplayer.IsOpen)
                    {
                        var worldPose = Transformation.FromTransformRelativeToWorld(simulationTransform);
                        ClampToSensibleValues(ref worldPose);
                        var simulationPose = calibratedSpace.TransformPoseWorldToCalibrated(worldPose);
                        multiplayer.Transforms.UpdateValue("transform.simulation", simulationPose, parent: "root");
                    }

                    await UniTask.DelayFrame(1);
                }
            }
        }

        /// <summary>
        /// Callback for when the simulation pose value is changed in the multiplayer dictionary.
        /// </summary>
        private void RemoteSimulationPoseChanged()
        {
            // If manipulations are active, then I'm controlling my box position.
            if (!CurrentlyEditingScene)
            {
                CopyMultiplayerPoseToLocal();
            }
        }

        /// <summary>
        /// Handler for if the simulation pose lock is rejected.
        /// </summary>
        /// <remarks>
        /// If rejected, the manipulation is ended, and the simulation pose is set to the latest pose received, ignoring any user input. 
        /// </remarks>
        private void SimulationPoseLockRejected()
        {
            EndAllManipulations();
            CopyMultiplayerPoseToLocal();
        }

        /// <summary>
        /// Copy the pose stored in the multiplayer to the current scene transform.
        /// </summary>
        private void CopyMultiplayerPoseToLocal()
        {
            if (!multiplayer.Transforms.TryGetValue("simulation", out var remote))
                return;

            var worldPose = calibratedSpace.TransformPoseCalibratedToWorld(remote.Transformation);
            worldPose.CopyToTransformRelativeToParent(simulationTransform);
        }

        /// <summary>
        /// Attempt to start a grab manipulation on this box, with a 
        /// manipulator at the current pose.
        /// </summary>
        public IActiveManipulation StartGrabManipulation(UnitScaleTransformation manipulatorPose)
        {
            if (manipulable.StartGrabManipulation(manipulatorPose) is IActiveManipulation
                    manipulation)
            {
                manipulations.Add(manipulation);
                manipulation.ManipulationEnded += () => OnManipulationEnded(manipulation);
                return manipulation;
            }

            return null;
        }

        /// <summary>
        /// Callback for when a manipulation is ended by the user.
        /// </summary>
        private void OnManipulationEnded(IActiveManipulation manipulation)
        {
            manipulations.Remove(manipulation);
            // If manipulations are over, then release the lock.
            if (!CurrentlyEditingScene && multiplayer.IsOpen)
            {
                multiplayer.SimulationPose.ReleaseLock();
                CopyMultiplayerPoseToLocal();
            }
        }

        private void ClampToSensibleValues(ref Transformation worldPose)
        {
            if (float.IsNaN(worldPose.Position.x)
             || float.IsNaN(worldPose.Position.y)
             || float.IsNaN(worldPose.Position.z))
                worldPose.Position = Vector3.zero;
            worldPose.Position = Vector3.ClampMagnitude(worldPose.Position, MaxOffset);

            var scale = Mathf.Clamp(Mathf.Abs(worldPose.Scale.x), MinScale, MaxScale);

            if (float.IsNaN(scale))
                worldPose.Scale = new Vector3(-1f, 1f, 1f);
            else
                worldPose.Scale = new Vector3(
                    scale * Mathf.Sign(worldPose.Scale.x),
                    scale * Mathf.Sign(worldPose.Scale.y),
                    scale * Mathf.Sign(worldPose.Scale.z)
                );
        }

        private void EndAllManipulations()
        {
            foreach (var manipulation in manipulations.ToList())
                manipulation.EndManipulation();
        }
    }
}