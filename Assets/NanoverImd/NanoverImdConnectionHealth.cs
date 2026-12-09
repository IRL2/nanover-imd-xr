using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace NanoverImd
{
    public sealed class NanoverImdConnectionHealth : MonoBehaviour
    {
#pragma warning disable 0649
        [SerializeField]
        private NanoverImdSimulation simulation;
#pragma warning restore 0649

        public bool ReportToState = false;

        public int Frame;
        public int State;
        public int RTT;
        public int FPS;

        private List<float> dts = new List<float>();

        private void OnEnable()
        {
            StartCoroutine(UpdateFPS());

            IEnumerator UpdateFPS()
            {
                while (true)
                {
                    dts.Add(Time.smoothDeltaTime);
                    while (dts.Count > 30)
                        dts.RemoveAt(0);
                    yield return new WaitForSeconds(1/30f);
                }
            }
        }

        private Dictionary<string, object> healthDict = new Dictionary<string, object>();

        private void Update()
        {
            UpdateSuggestedParameters();

            Frame = CheckTimes(simulation.Trajectory.MessageReceiveTimes);
            State = CheckTimes(simulation.Multiplayer.MessageReceiveTimes);
            RTT = Mathf.RoundToInt(simulation.Multiplayer.LastIndexRTT * 1000);
            FPS = Mathf.RoundToInt(dts.Count/dts.Sum());

            if (ReportToState)
            {
                var id = simulation.Multiplayer.AccessToken;

                healthDict.Clear();
                healthDict["frame"] = Frame;
                healthDict["state"] = State;
                healthDict["rtt"] = RTT;
                healthDict["fps"] = FPS;

                simulation.Multiplayer.SetSharedState($"report.connection.health.{id}", healthDict);
            }

            int CheckTimes(IEnumerable<float> times)
            {
                var count = 0;
                var now = Time.realtimeSinceStartup;

                foreach (var time in times.Reverse())
                {
                    if (now - time < 1)
                    {
                        count += 1;
                    } 
                }

                return count;
            }
        }

        private void UpdateSuggestedParameters()
        {
            const string reportKey = "suggested.report.connection.health";

            if (simulation.Multiplayer.GetSharedState(reportKey) is bool report)
            {
                ReportToState = report;
            }
        }
    }
}