using Cysharp.Threading.Tasks;
using Essd;
using WebSocketTypes;
using Nanover.Core.Math;
using Nanover.Frontend.Manipulation;
using Nanover.Network.Multiplayer;
using Nanover.Network.Trajectory;
using Nanover.Visualisation;
using NanoverImd.Interaction;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;
using Nerdbank.MessagePack;

using CommandArguments = System.Collections.Generic.Dictionary<string, object>;
using CommandReturn = System.Collections.Generic.Dictionary<string, object>;
using WebDiscovery;
using NativeWebSocket;


#if UNITY_EDITOR
using UnityEditor;
#endif

namespace NanoverImd
{
    using CommandCallback = System.Func<CommandArguments, CommandReturn>;

    public class NanoverImdSimulation : MonoBehaviour, WebSocketMessageSource
    {
        private const string CommandRadiallyOrient = "multiuser/radially-orient-origins";

        /// <summary>
        /// The transform that represents the box that contains the simulation.
        /// </summary>
        [SerializeField]
        private Transform simulationSpaceTransform;

        /// <summary>
        /// The transform that represents the actual simulation.
        /// </summary>
        [SerializeField]
        private Transform rightHandedSimulationSpace;

        [SerializeField]
        private InteractableScene interactableScene;

        [SerializeField]
        private NanoverImdApplication application;

        [Header("Frame Options")]
        public bool DiscardVelocities;
        public bool DiscardForces;
        public uint[] ParticlesSubset;

        public TrajectorySession Trajectory { get; } = new TrajectorySession();
        public MultiplayerSession Multiplayer { get; } = new MultiplayerSession();

        public ParticleInteractionCollection Interactions;

        public bool Connected => websocket?.State == WebSocketState.Open;

        public bool Running => Connected || playback != null;

        public bool InLocalPlayback => playback != null;

        /// <summary>
        /// The address of the server this client is connected or connecting
        /// to, as typed or looked up. Null when not connected to a server.
        /// </summary>
        public string ServerAddress { get; private set; }

        private WebSocket websocket;
        private NanoverRecordingPlayback playback;
        
        /// <summary>
        /// The route through which simulation space can be manipulated with
        /// gestures to perform translation, rotation, and scaling.
        /// </summary>
        public ManipulableScenePose ManipulableSimulationSpace { get; private set; }

        /// <summary>
        /// The route through which simulated particles can be manipulated with
        /// grabs.
        /// </summary>
        public ManipulableParticles ManipulableParticles { get; private set; }

        public SynchronisedFrameSource FrameSynchronizer { get; private set; }

        public event Action SessionOpened;
        public event Action SessionClosed;

        public event Action<Message> OnMessage;

        private MessagePackSerializer serializer;

        private UniTask SendWebsocketMessage(Message message)
        {
            if (!Connected)
            {
                return UniTask.FromCanceled();
            }

            var bytes = serializer.Serialize(message, Witness.ShapeProvider);
            return websocket.Send(bytes).AsUniTask();
        }

        private void OnWebSocketClose(WebSocketCloseCode code)
        {
            Close();
        }

        private float playbackTimeSinceMessage = 0;
        public void ConnectRecordingReader(NanoverRecordingReader reader)
        {
            bool calibrated = false;
            bool scene = false;
            bool box = false;

            Close();

            gameObject.SetActive(true);
            SessionOpened?.Invoke();
            Multiplayer.OpenClientFake();

            void CheckCalibrate()
            {
                if (calibrated)
                    return;

                if (scene && box)
                {
                    calibrated = true;
                    application.RecalibrateToBoxAroundCamera();
                }
            }

            playback = new NanoverRecordingPlayback(reader);
            playback.PlaybackMessage += (message) =>
            {
                playbackTimeSinceMessage = 0;

                if (message.FrameUpdate is { } frameUpdate)
                {
                    Trajectory.ReceiveFrameUpdate(frameUpdate);

                    box = true;
                    CheckCalibrate();
                }

                if (message.StateUpdate is { } stateUpdate)
                {
                    Multiplayer.ReceiveStateUpdate(stateUpdate);

                    scene = true;
                    CheckCalibrate();
                }
            };

            playback.PlaybackReset += () =>
            {
                playbackTimeSinceMessage = 0;

                Trajectory.Clear();
                Multiplayer.Clear();
            };

            playback.Reset();
        }

        public async UniTask ConnectAddressOrCode(string text)
        {
            if (text.StartsWith("wss://") || text.StartsWith("ws://"))
            {
                await ConnectWebSocket(text);
            }
            else
            {
                var discovery = new Discovery { Host = "irl-discovery.onrender.com" };
                var entry = await discovery.GetEntry(text);
                await ConnectWebSocket(entry.info.ws ?? entry.info.wss);
            }
        }

        [ContextMenu("Resend Frame Options")]
        private void SendConfig()
        {
            var message = new Message
            {
                ControlUpdate = new Dictionary<string, object>
                {
                    { "frame.discard_velocities", DiscardVelocities },
                    { "frame.discard_forces", DiscardForces },
                    { "frame.particles_subset", (ParticlesSubset?.Length ?? 0) > 0 ? ParticlesSubset : null },
                }
            };

            SendWebsocketMessage(message);
        }

        public UniTask ConnectWebSocket(string address)
        {
            Close();

            ServerAddress = address;
            websocket = new WebSocket(address);
            
            websocket.OnMessage += (bytes) =>
            {
                var message = serializer.Deserialize<Message>(bytes, Witness.ShapeProvider)!;
                OnMessage?.Invoke(message);
            };

            Trajectory.OpenClient(this);
            Multiplayer.OpenClient(this, SendWebsocketMessage);

            websocket.OnOpen += () =>
            {
                gameObject.SetActive(true);
                SessionOpened?.Invoke();

                RefreshCommandRegistrations();
            };

            websocket.OnClose += OnWebSocketClose;

            OnMessage += (Message message) =>
            {
                if (message.CommandUpdate is { } update)
                    ReceiveWebSocketCommand(update);
            };

            return websocket.Connect().AsUniTask();
        }

        private Dictionary<string, CommandCallback> commandCallbacks = new Dictionary<string, CommandCallback>();
        private Dictionary<string, CommandCallback> trueCallbacks = new Dictionary<string, CommandCallback>();

        public void RegisterCommand(string name, CommandCallback callback, CommandArguments args = null)
        {
            commandCallbacks[name] = callback;

            var message = new Message
            {
                CommandUpdate = new CommandUpdate
                {
                    Register = new CommandRegister
                    {
                        Name = name,
                        Arguments = args,
                    },
                }
            };

            RefreshCommandRegistrations();
        }

        private void RefreshCommandRegistrations()
        {
            trueCallbacks.Clear();

            foreach (var (name, callback) in commandCallbacks)
            {
                var trueName = $"{Multiplayer.AccessToken}/{name}";
                trueCallbacks[trueName] = callback;

                var message = new Message
                {
                    CommandUpdate = new CommandUpdate
                    {
                        Register = new CommandRegister
                        {
                            Name = trueName,
                            Arguments = null,
                        },
                    }
                };

                SendWebsocketMessage(message);
            }
        }

        private void FulfillRequest(CommandRequest request)
        {
            if (!trueCallbacks.TryGetValue(request.Name, out var callback))
                return;

            var result = callback(request.Arguments);

            var message = new Message
            {
                CommandUpdate = new CommandUpdate
                {
                    Request = new CommandRequest { Id = request.Id, Name = request.Name },
                    Response = result ?? new CommandReturn(),
                }
            };

            SendWebsocketMessage(message);
        }

        private Dictionary<int, UniTaskCompletionSource<CommandReturn>> pendingCommands = new Dictionary<int, UniTaskCompletionSource<CommandReturn>>();

        private void ReceiveWebSocketCommand(CommandUpdate update)
        {
            if (update.Response is { } && pendingCommands.Remove(update.Request.Id, out var source))
                source.TrySetResult(update.Response.StringifyStructureKeys() as CommandArguments);
            else if (update.Request is { })
                FulfillRequest(update.Request);
        }

        private UniTask<CommandReturn> RunWebSocketCommand(string name, CommandArguments args = null)
        {
            var source = new UniTaskCompletionSource<CommandReturn>();

            var id = UnityEngine.Random.Range(0, int.MaxValue);
            pendingCommands[id] = source;

            var message = new Message
            {
                CommandUpdate = new CommandUpdate
                {
                    Request = new CommandRequest
                    {
                        Name = name,
                        Arguments = args,
                        Id = id,
                    },
                }
            };

            SendWebsocketMessage(message);
            return source.Task;
        }

        private void Awake()
        {
            serializer = new MessagePackSerializer().WithDynamicObjectConverter();

            Interactions = new ParticleInteractionCollection(Multiplayer);
            
            ManipulableSimulationSpace = new ManipulableScenePose(simulationSpaceTransform,
                                                                  Multiplayer,
                                                                  application.CalibratedSpace);

            ManipulableParticles = new ManipulableParticles(rightHandedSimulationSpace,
                                                            Interactions,
                                                            interactableScene);

            FrameSynchronizer = gameObject.GetComponent<SynchronisedFrameSource>();
            if (FrameSynchronizer == null)
                FrameSynchronizer = gameObject.AddComponent<SynchronisedFrameSource>();
            FrameSynchronizer.FrameSource = Trajectory;

#if UNITY_EDITOR
            // Unity crashes if we don't disconnect ASAP before leaving playmode (due to YAHH http I think)
            EditorApplication.playModeStateChanged += (state) =>
            {
                if (state == PlayModeStateChange.ExitingPlayMode)
                    Close();
            };
#endif
        }

        private void OnApplicationQuit()
        {
            Close();
        }

        private void OnDestroy()
        {
            Close();
        }

        public void Disconnect()
        {
            Close();
        }

        /// <summary>
        /// Connect to services as advertised by an ESSD service hub.
        /// </summary>
        public void Connect(ServiceHub hub)
        {
            Debug.Log($"Connecting to {hub.Name} ({hub.Id})");
            var services = hub.Properties["services"] as JObject;

            if (GetServicePort("ws") is int port)
            {
                var address = $"ws://{hub.Address}:{port}";
                ConnectWebSocket(address).Forget();
            }
            else
            {
                throw new Exception("NO SERVER!");
            }

            int? GetServicePort(string name)
            {
                return services.ContainsKey(name) ? services[name].ToObject<int>() : null;
            }
        }

        public void Connect(DiscoveryEntry entry)
        {
            var address = entry.info.ws ?? entry.info.wss;
            Debug.Log($"Connecting to {entry.info.name} ({address})");
            ConnectWebSocket(address).Forget();
        }

        /// <summary>
        /// Run an ESSD search and connect to the first service found, or none
        /// if the timeout elapses without finding a service.
        /// </summary>
        public async UniTask AutoConnect(int millisecondsTimeout = 1000)
        {
            var client = new Client();
            var services = await Task.Run(() => client.SearchForServices(millisecondsTimeout));
            if (services.Count > 0)
                Connect(services.First());
        }

        /// <summary>
        /// Close all sessions.
        /// </summary>
        public void Close()
        { 
            if (this.websocket == null && playback == null)
                return;

            playback = null;

            var websocket = this.websocket;
            this.websocket = null;
            ServerAddress = null;

            if (websocket!=null)
            {
                websocket.OnClose -= OnWebSocketClose;
                websocket.Close().AsUniTask().Forget();
            }

            gameObject.SetActive(false);

            OnMessage = null;

            pendingCommands.Clear();
            ManipulableParticles?.ClearAllGrabs();

            Trajectory.CloseClient();
            Multiplayer.CloseClient();

            SessionClosed?.Invoke();
        }

        private void Update()
        {
            UpdateWebsocket();
            UpdatePlayback();
        }

        private void UpdateWebsocket()
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            websocket?.DispatchMessageQueue();
#endif
        }

        private void UpdatePlayback()
        {
            const float maxDeltaTime = 1/20f;
            const float maxMessageGap = 1/28f;

            if (playback != null && !playback.IsPaused)
            {
                var dt = Mathf.Min(Time.deltaTime, maxDeltaTime);

                playbackTimeSinceMessage += dt;
                playback.AdvanceBySeconds(dt);

                // skip over recording hitches
                if (playbackTimeSinceMessage > maxMessageGap)
                {
                    playback.StepOneEntry();
                }
            }
        }

        public UniTask<CommandReturn> RunCommand(string command, CommandArguments arguments = null)
        {
            if (!Connected)
                return UniTask.FromCanceled<CommandReturn>();

            return RunWebSocketCommand(command, arguments);
        }

        public void PlayTrajectory()
        {
            if (InLocalPlayback)
                playback.Play();
            else
                RunCommand(TrajectorySession.CommandPlay);
        }

        public void PauseTrajectory()
        {
            if (InLocalPlayback)
                playback.Pause();
            else
                RunCommand(TrajectorySession.CommandPause);
        }

        public void ResetTrajectory()
        {
            if (InLocalPlayback)
                playback.Reset();
            else
                RunCommand(TrajectorySession.CommandReset);
        }

        public void StepForwardTrajectory()
        {
            if (InLocalPlayback)
                playback.StepOneFrame();
            else
                RunCommand(TrajectorySession.CommandStep);
        }


        public void StepBackwardTrajectory()
        {
            Trajectory.StepBackward();
        }

        /// <summary>
        /// Reset the box to the unit position.
        /// </summary>
        public void ResetBox()
        {
            var calibPose = application.CalibratedSpace
                                       .TransformPoseWorldToCalibrated(Transformation.Identity);
            Multiplayer.SimulationPose.UpdateValueWithLock(calibPose);
        }

        /// <summary>
        /// Run the radial orientation command on the server. This generates
        /// shared state values that suggest relative origin positions for all
        /// connected users.
        /// </summary>
        public void RunRadialOrientation()
        {
            RunCommand(
                CommandRadiallyOrient, 
                new Dictionary<string, object> { ["radius"] = .01 }
            );
        }
    }
}