
using Texel.Adapter;
using UdonSharp;
using UnityEngine;
using VRC.SDK3.Data;
using VRC.SDKBase;
using VRC.Udon;

// SharedImageDownloadAdapter adapts the generic image download adapter interface to the shared download manager.
//
// This allows other objects using the adapters to share textures without explicitly knowing about the concept of
// claims.  This depends on those objects never trying to release the same image texture more than once for each
// request made, otherwise the underlying resource may be released while some objects are still using it.

namespace Texel
{
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class SharedImageDownloadAdapter : ImageDownloadAdapter
    {
        [SerializeField] internal SharedImageDownloadManager imageDownloadManager;
        [SerializeField] internal float defaultPriority = 0;

        private DataDictionary claims;
        private DataDictionary textureMap;

        void Start()
        {
            claims = new DataDictionary();
            textureMap = new DataDictionary();
        }

        public override void _RequestImage(VRCUrl url, Component handler, string eventName, string textureArgName)
        {
            if (url == null || url.Get() == "")
                return;

            string urlstr = url.Get();

            DataDictionary entry = new DataDictionary();
            entry["handler"] = new DataToken(handler);
            entry["event"] = eventName;
            entry["arg"] = textureArgName;

            claims[0] = entry;

            int token = imageDownloadManager._RequestImage(url, this, nameof(_InternalOnImageReady), defaultPriority);

            claims.Remove(0);
            claims[token] = entry;

            if (entry.ContainsKey("texture"))
                _ForwardClaim(token, entry);
        }

        public override void _ReleaseImage(Texture texture)
        {
            if (!texture)
                return;

            DataToken token = new DataToken(texture);
            if (!textureMap.TryGetValue(token, out var tokenData))
                return;

            DataList tokenList = tokenData.DataList;
            int lastIdx = tokenList.Count - 1;
            int claimToken = tokenList[lastIdx].Int;
            tokenList.RemoveAt(lastIdx);

            imageDownloadManager._ReleaseImage(claimToken);
            claims.Remove(claimToken);

            if (tokenList.Count == 0)
                textureMap.Remove(token);
        }

        public void _InternalOnImageReady()
        {
            int token = imageDownloadManager.CurrentClaim;
            Texture tex = imageDownloadManager.CurrentImage;

            int lookupKey = claims.ContainsKey(token) ? token : 0;
            if (!claims.TryGetValue(lookupKey, out var entryToken))
                return;

            DataDictionary entry = entryToken.DataDictionary;
            entry["texture"] = new DataToken(tex);

            if (tex)
            {
                DataToken texKey = new DataToken(tex);
                if (textureMap.TryGetValue(texKey, out var listToken))
                    listToken.DataList.Add(token);
                else
                {
                    DataList tokenList = new DataList();
                    tokenList.Add(token);
                    textureMap[texKey] = tokenList;
                }
            }

            if (lookupKey == token)
                _ForwardClaim(token, entry);
        }

        void _ForwardClaim(int token, DataDictionary entry)
        {
            UdonBehaviour handler = (UdonBehaviour)entry["handler"].Reference;
            string eventName = entry["event"].String;
            string arg = entry["arg"].String;

            if (handler == null || eventName == null)
                return;

            if (!string.IsNullOrEmpty(arg) && entry.TryGetValue("texture", out var texToken))
                handler.SetProgramVariable(arg, (Texture)texToken.Reference);

            handler.SendCustomEvent(eventName);
        }
    }
}
