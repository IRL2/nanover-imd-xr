using Cysharp.Threading.Tasks;
using Nanover.Core;
using Nanover.Core.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using UnityEngine;
using UnityEngine.Networking;

namespace NanoverImd
{
    [DataContract]
    public class ResourceRecord
    {
        [DataMember(Name = "key")]
        public string Key;
        [DataMember(Name = "type")]
        public string Type;
    }

    public class NanoverImdRemoteResourcesManager : MonoBehaviour
    {
        [SerializeField]
        private NanoverImdSimulation nanover;

        [Header("Audio")]
        [SerializeField]
        private AudioClip audioFallback;

        private HashSet<string> fetching = new HashSet<string>();
        private Dictionary<string, ResourceRecord> resourcesIndex = new Dictionary<string, ResourceRecord>();
        private Dictionary<string, Texture2D> resource2texture = new Dictionary<string, Texture2D>();
        private Dictionary<string, AudioClip> resource2audioclip = new Dictionary<string, AudioClip>();

        public AudioClip GetAudioClip(string resourceId)
        {
            PreloadAudio(resourceId);

            if (resource2audioclip.TryGetValue(resourceId, out var audio))
                return audio;

            return audioFallback;
        }

        public Texture2D GetTexture(string resourceId)
        {
            PreloadTexture(resourceId);

            if (resource2texture.TryGetValue(resourceId, out var texture))
                return texture;

            return null;
        }

        private void Awake()
        {
            nanover.Multiplayer.SharedStateDictionaryKeyUpdated += OnKeyUpdated;
            nanover.Multiplayer.SharedStateDictionaryKeyRemoved += OnKeyRemoved;

            void OnKeyUpdated(string key, object value)
            {
                if (key == "resources.index")
                    OnResourcesIndexUpdated();
            }

            void OnKeyRemoved(string key)
            {
                if (key == "resources.index")
                    OnResourcesIndexUpdated();
            }
        }

        private void OnResourcesIndexUpdated()
        {
            if (nanover.Multiplayer.GetSharedState("resources.index") is { } raw)
            {
                resourcesIndex = Serialization.FromDataStructure<Dictionary<string, ResourceRecord>>(raw);
            }
            else
            {
                resourcesIndex.Clear();
            }

            Refresh();
        }

        public void Refresh()
        {
            foreach (var record in resourcesIndex.Values)
            {
                if (fetching.Contains(record.Key))
                    continue;

                if (record.Type == "ogg")
                    PreloadAudio(record.Key);

                if (record.Type == "png")
                    PreloadTexture(record.Key);
            }

            foreach (var key in resource2audioclip.Keys.Where(key => !resourcesIndex.ContainsKey(key)).ToList())
                DisposeAudio(key);

            foreach (var key in resource2texture.Keys.Where(key => !resourcesIndex.ContainsKey(key)).ToList())
                DisposeTexture(key);
        }

        public void PreloadTexture(string resourceId)
        {
            if (!resource2texture.TryGetValue(resourceId, out var audio))
                FetchTexture(resourceId);
        }

        private async void FetchTexture(string resourceId)
        {
            fetching.Add(resourceId);

            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false);
            resource2texture[resourceId] = texture;

            var bytes = await FetchData(resourceId);
            ImageConversion.LoadImage(texture, bytes);

            fetching.Remove(resourceId);
        }

        private void DisposeTexture(string resourceId)
        {
            if (resource2texture.Remove(resourceId, out var texture))
                Destroy(texture);
        }

        public void PreloadAudio(string resourceId)
        {
            if (!resource2audioclip.TryGetValue(resourceId, out var audio))
                FetchAudio(resourceId);
        }

        private async void FetchAudio(string resourceId)
        {
            fetching.Add(resourceId);

            var bytes = await FetchData(resourceId);
            var path = $"{Application.temporaryCachePath}/{resourceId}.ogg";

            if (bytes != null)
            {
                await File.WriteAllBytesAsync(path, bytes);
                using (UnityWebRequest www = UnityWebRequestMultimedia.GetAudioClip($"file://{path}", AudioType.OGGVORBIS))
                {
                    await www.SendWebRequest();

                    if (www.result == UnityWebRequest.Result.Success)
                        resource2audioclip[resourceId] = DownloadHandlerAudioClip.GetContent(www);
                    else
                        resource2audioclip.Remove(resourceId);
                }
            }

            fetching.Remove(resourceId);
        }

        private void DisposeAudio(string resourceId)
        {
            if (resource2audioclip.Remove(resourceId, out var audioclip))
                Destroy(audioclip);
        }

        public async UniTask<byte[]> FetchData(string resourceId)
        {
            var response = await nanover.RunCommand("resources/fetch", new Dictionary<string, object> { { "key", resourceId } });

            if (response.TryGetValue("data", out byte[] bytes))
                return bytes;

            return null;
        }
    }
}