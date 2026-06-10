using UdonSharp;
using UnityEngine;
using VRC.SDK3.Data;
using VRC.SDK3.Image;
using VRC.SDKBase;
using VRC.Udon;

namespace Texel
{
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class SharedImageDownloadManager : ImageDownloadManager
    {
        [SerializeField] protected internal int imageLimit = 40;

        protected int nextClaimToken = 1;

        protected int dispatchClaim;

        protected DataList requestQueue;
        protected DataList requestPriority;

        protected DataDictionary imageData;
        protected DataDictionary claims;

        protected int availableImageCount = 0;

        // requestQueue Structure:
        // [ DataToken(VRCUrl), ... ]

        // 

        // imageData Structure:
        // { urlstr: {
        //     state: STATE_QUEUED / STATE_DOWNLOADING / STATE_AVAILABLE / STATE_ERROR,
        //     url: DataToken(VRCUrl),
        //     claims: [ int, ... ],
        //     priority: float // (min aggregate of claims priorities at any given time)
        //     image: DataToken(IVRCImageDownload),
        // }, ... }

        // claims Structure:
        // { int: {
        //     url: DataToken(VRCUrl),
        //     handler: DataToken(Component),
        //     event: string,
        //     priority: float,
        // }, ... }

        private void Start()
        {
            _EnsureInit();
        }

        protected override void _Init()
        {
            base._Init();

            requestQueue = new DataList();
            requestPriority = new DataList();

            imageData = new DataDictionary();
            claims = new DataDictionary();
        }

        public virtual int CurrentClaim
        {
            get { return dispatchClaim; }
        }

        public virtual int _RequestImage(VRCUrl url, Component handler, string eventName, float priority = 0)
        {
            _EnsureInit();

            DataToken urlToken = new DataToken(url);
            string urlstr = url.Get();

            DataDictionary infoObj;
            if (imageData.TryGetValue(urlstr, out var infoToken))
                infoObj = infoToken.DataDictionary;
            else
            {
                infoObj = new DataDictionary();
                infoObj["state"] = STATE_QUEUED;
                infoObj["url"] = urlToken;
                infoObj["claims"] = new DataList();
                infoObj["priority"] = priority;

                imageData[urlstr] = infoObj;

                _ConditionalEnqueue(urlToken, priority);
            }

            int claim = nextClaimToken++;

            _DebugLog($"Request image: url={urlstr}, handler={handler.gameObject.name}, event={eventName} -> claim={claim}");

            DataDictionary claimObj = new DataDictionary();
            claimObj["url"] = urlToken;
            claimObj["handler"] = new DataToken(handler);
            claimObj["event"] = eventName;
            claimObj["priority"] = priority;
            claims[claim] = claimObj;

            infoObj["claims"].DataList.Add(claim);

            _RefreshImagePriority(infoObj);

            int state = infoObj["state"].Int;
            if (state == STATE_AVAILABLE)
                _UpdateAvailable(urlstr, infoObj["priority"].Float);

            if (state == STATE_AVAILABLE && infoObj.TryGetValue("image", out var imageToken))
            {
                IVRCImageDownload image = (IVRCImageDownload)imageToken.Reference;
                if (image != null)
                    _DispatchImage(image, claim);
            }
            else
                _DownloadNextImage();

            return claim;
        }

        public virtual void _ReleaseImage(int claimToken)
        {
            _EnsureInit();
            if (claims.TryGetValue(claimToken, out var claimInfoToken))
            {
                DataDictionary claimInfo = claimInfoToken.DataDictionary;
                if (claimInfo.TryGetValue("url", out var urlToken))
                {
                    _ReleaseImage(claimToken, (VRCUrl)urlToken.Reference);
                    claims.Remove(claimToken);
                }
            }
        }

        public virtual bool _RefreshImage(int claimToken)
        {
            _EnsureInit();
            if (claims.TryGetValue(claimToken, out var claimInfoToken))
            {
                DataDictionary claimInfo = claimInfoToken.DataDictionary;
                if (claimInfo.TryGetValue("url", out var urlToken))
                    return _RefreshImage((VRCUrl)urlToken.Reference);
            }

            return false;
        }

        public virtual bool _RefreshImage(VRCUrl url, float priority = 0)
        {
            _EnsureInit();
            if (url == null || url == VRCUrl.Empty)
                return false;

            DataToken urlToken = new DataToken(url);
            string urlstr = url.Get();

            _DebugLog($"Refreshing {urlstr}");

            DataDictionary infoObj;
            if (imageData.TryGetValue(urlstr, out var infoToken))
                infoObj = infoToken.DataDictionary;
            else
                return false;

            DataToken state = infoObj["state"];
            if (state == STATE_DOWNLOADING)
                return true;

            if (state == STATE_AVAILABLE)
            {
                availableImageCount -= 1;
                _RemoveAvailable(urlstr);
            }

            infoObj["state"] = STATE_QUEUED;

            _ConditionalEnqueue(urlToken, priority);
            _DownloadNextImage();

            return true;
        }

        public virtual void _RefreshImages()
        {
            _EnsureInit();

            DataList urls = imageData.GetKeys();
            _DebugLog($"Refreshing {urls.Count} images");

            for (int i = 0; i < urls.Count; i++)
            {
                if (imageData.TryGetValue(urls[i], out var infoToken))
                {
                    DataDictionary infoObj = infoToken.DataDictionary;
                    if (infoObj.TryGetValue("url", out var urlToken))
                        _RefreshImage((VRCUrl)urlToken.Reference);
                }
            }
        }

        public override bool _TryGetNextDownload(out VRCUrl url)
        {
            url = null;

            while (requestQueue.Count > 0)
            {
                float priority = requestPriority[0].Float;
                VRCUrl candidateUrl = (VRCUrl)requestQueue[0].Reference;

                requestQueue.RemoveAt(0);
                requestPriority.RemoveAt(0);

                if (candidateUrl == null || candidateUrl.Get() == "")
                    continue;

                if (!_WouldSurviveEviction(priority))
                {
                    _DeleteImageEntry(candidateUrl);
                    continue;
                }

                url = candidateUrl;
                return true;
            }

            return false;
        }

        public override void _OnDownloadStarted(VRCUrl url, IVRCImageDownload download)
        {
            if (imageData.TryGetValue(url.Get(), out var infoToken))
            {
                DataDictionary infoObj = infoToken.DataDictionary;

                infoObj["state"] = STATE_DOWNLOADING;

                if (infoObj.TryGetValue("prevImage", out var prevToken))
                {
                    IVRCImageDownload prev = (IVRCImageDownload)prevToken.Reference;
                    if (prev != null)
                        prev.Dispose();

                    infoObj.Remove("prevImage");
                }

                if (infoObj.TryGetValue("image", out var imageToken))
                    infoObj["prevImage"] = imageToken;

                infoObj["image"] = new DataToken(download);
            }
        }

        public override void _OnDownloadCompleted(IVRCImageDownload result, bool error)
        {
            _DispatchImage(result, error);
            _EvictOverLimit();
        }

        protected virtual void _DispatchImage(IVRCImageDownload imageDownload, bool error)
        {
            string urlstr = imageDownload.Url.Get();
            if (imageData.TryGetValue(urlstr, out var infoToken))
            {
                DataDictionary infoObj = infoToken.DataDictionary;
                DataList infoClaims = infoObj["claims"].DataList;

                if (!error && imageDownload.State == VRCImageDownloadState.Complete)
                {
                    int state = _GetImageStateOrDefault(infoObj);
                    if (state != STATE_AVAILABLE)
                    {
                        infoObj["state"] = STATE_AVAILABLE;

                        availableImageCount += 1;
                        _InsertAvailable(urlstr, _GetImagePriorityOrDefault(infoObj));
                    }
                }
                else
                    infoObj["state"] = STATE_ERROR;

                for (int i = 0; i < infoClaims.Count; i++)
                    _DispatchImage(imageDownload, infoClaims[i].Int);

                if (infoObj.TryGetValue("prevImage", out var prevImageToken))
                {
                    _DebugLog($"Disposing previous image for {imageDownload.Url}");
                    IVRCImageDownload image = (IVRCImageDownload)prevImageToken.Reference;
                    if (image != null)
                        image.Dispose();

                    infoObj.Remove("prevImage");
                }
            }
        }

        protected virtual void _DispatchImage(IVRCImageDownload imageDownload, int claim)
        {
            dispatchDownload = imageDownload;
            dispatchClaim = claim;

            if (claims.TryGetValue(dispatchClaim, out var claimInfoToken))
            {
                DataDictionary claimInfo = claimInfoToken.DataDictionary;
                UdonBehaviour handler = (UdonBehaviour)claimInfo["handler"].Reference;
                string handlerEvent = claimInfo["event"].String;

                handler.SendCustomEvent(handlerEvent);
            }
        }

        void _EvictOverLimit()
        {
            if (imageLimit <= 0)
                return;

            while (availableImageCount > imageLimit)
            {
                int last = availImageKeys.Count - 1;
                if (last < 0)
                    return;

                string key = availImageKeys[last].String;
                float priority = availImagePriority[last].Float;

                if (!imageData.TryGetValue(key, out var infoToken))
                {
                    _RemoveAvailable(last);
                    continue;
                }

                DataDictionary infoObj = infoToken.DataDictionary;
                if (infoObj.TryGetValue("image", out var imageToken))
                {
                    IVRCImageDownload image = (IVRCImageDownload)imageToken.Reference;
                    if (image != null)
                    {
                        _DebugLog($"Evicting image: url={key}, priority={priority}");
                        _DisposeImage(image);
                    }
                }

                _RemoveAvailable(last);
                availableImageCount -= 1;

                imageData.Remove(key);
            }
        }

        bool _WouldSurviveEviction(float priority)
        {
            if (imageLimit <= 0)
                return true;

            if (availableImageCount < imageLimit)
                return true;

            if (availImagePriority.Count == 0)
                return true;

            float worstPriority = availImagePriority[availImagePriority.Count - 1].Float;

            return priority < worstPriority;
        }

        void _UpdateAvailable(string key, float newPriority)
        {
            DataToken token = new DataToken(key);
            int index = availImageKeys.IndexOf(token);
            if (index > -1)
            {
                if (availImagePriority[index].Float == newPriority)
                    return;

                _RemoveAvailable(index);
            }

            _InsertAvailable(token, newPriority);
        }

        void _RefreshImagePriority(DataDictionary infoObj)
        {
            if (!infoObj.TryGetValue("claims", out var claimsToken))
                return;

            DataList claimList = claimsToken.DataList;
            float minPriority = float.MaxValue;

            for (int i = 0; i < claimList.Count; i++)
            {
                int claimId = claimList[i].Int;

                if (claims.TryGetValue(claimId, out var claimToken))
                {
                    DataDictionary claimObj = claimToken.DataDictionary;
                    if (claimObj.TryGetValue("priority", out var pToken))
                    {
                        float p = pToken.Float;
                        if (p < minPriority)
                            minPriority = p;
                    }
                }
            }

            if (minPriority == float.MaxValue)
                minPriority = 0;

            infoObj["priority"] = minPriority;
        }

        void _ConditionalEnqueue(DataToken urlToken, float priority)
        {
            bool shouldInsert = true;
            int existingIndex = requestQueue.IndexOf(urlToken);
            if (existingIndex > -1)
            {
                if (priority == requestPriority[existingIndex].Float)
                    shouldInsert = false;
                else
                {
                    requestQueue.RemoveAt(existingIndex);
                    requestPriority.RemoveAt(existingIndex);
                }
            }

            if (shouldInsert)
            {
                int insertIndex = _FindFirstGreater(requestPriority, priority);
                requestQueue.Insert(insertIndex, urlToken);
                requestPriority.Insert(insertIndex, priority);
            }
        }

        protected virtual void _ReleaseImage(int claimToken, VRCUrl url)
        {
            string urlstr = url.Get();
            _DebugLog($"Release image: url={urlstr}, claim={claimToken}");

            if (imageData.TryGetValue(urlstr, out var infoToken))
            {
                DataDictionary infoObj = infoToken.DataDictionary;
                int state = _GetImageStateOrDefault(infoObj);

                int claimCount = 0;
                if (infoObj.TryGetValue("claims", out var infoClaimsToken))
                {
                    DataList claimList = infoClaimsToken.DataList;
                    claimList.Remove(claimToken);
                    claimCount = claimList.Count;

                    if (claimCount > 0)
                    {
                        _RefreshImagePriority(infoObj);

                        if (state == STATE_AVAILABLE)
                            _UpdateAvailable(urlstr, infoObj["priority"].Float);
                    }
                }

                if (claimCount == 0)
                {
                    if (state == STATE_AVAILABLE)
                    {
                        availableImageCount -= 1;
                        _RemoveAvailable(urlstr);
                    }
                    else if (state == STATE_QUEUED)
                    {
                        int removeIndex = requestQueue.IndexOf(new DataToken(url));
                        if (removeIndex > -1)
                        {
                            requestQueue.RemoveAt(removeIndex);
                            requestPriority.RemoveAt(removeIndex);
                        }
                    }

                    if (infoObj.TryGetValue("image", out var imageToken))
                    {
                        IVRCImageDownload image = (IVRCImageDownload)imageToken.Reference;
                        if (image != null)
                        {
                            _DebugLog($"No claims left, disposing image: url={urlstr}");
                            _DisposeImage(image);
                        }

                        infoObj.Remove("image");
                    }

                    imageData.Remove(urlstr);
                }
            }
        }

        void _DeleteImageEntry(VRCUrl url)
        {
            string urlstr = url.Get();
            DataToken urlToken = new DataToken(urlstr);

            if (!imageData.TryGetValue(urlstr, out var infoToken))
                return;

            DataDictionary infoObj = infoToken.DataDictionary;
            if (infoObj.TryGetValue("claims", out var claimsToken))
            {
                DataList claimList = claimsToken.DataList;

                for (int i = 0; i < claimList.Count; i++)
                {
                    int claimId = claimList[i].Int;
                    claims.Remove(claimId);
                }
            }

            int idx = requestQueue.IndexOf(urlToken);
            if (idx > -1)
            {
                requestQueue.RemoveAt(idx);
                requestPriority.RemoveAt(idx);
            }

            if (infoObj.TryGetValue("image", out var imageToken))
            {
                IVRCImageDownload image = (IVRCImageDownload)imageToken.Reference;
                if (image != null)
                    _DisposeImage(image);
            }

            if (infoObj.TryGetValue("prevImage", out var prevToken))
            {
                IVRCImageDownload image = (IVRCImageDownload)prevToken.Reference;
                if (image != null)
                    _DisposeImage(image);
            }

            if (_GetImageStateOrDefault(infoObj) == STATE_AVAILABLE)
            {
                availableImageCount -= 1;
                _RemoveAvailable(urlstr);
            }

            imageData.Remove(urlToken);
        }
    }
}
