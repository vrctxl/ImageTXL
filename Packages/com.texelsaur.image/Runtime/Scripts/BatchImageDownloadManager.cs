using VRC.SDKBase;
using System;
using UdonSharp;
using UnityEngine;
using VRC.SDK3.Data;
using VRC.SDK3.Image;

namespace Texel
{
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class BatchImageDownloadManager : ImageDownloadManager
    {
        [SerializeField] protected int imageLimit = 40;
        [SerializeField] protected int mobileImageLimit = 20;
        [SerializeField] protected int maxImageRetries = 3;

        protected int scanPerFrame = 24;
        protected int deletePerFrame = 4;
        protected int rebuildPerFrame = 24;
        protected int queueBuildPerFrame = 24;

        protected DataDictionary imageData;
        protected DataList imageDataPool;
        protected DataDictionary imageRetries;

        protected DataList requestQueue;
        protected DataList requestPriority;

        protected DataList imageKeys;
        protected DataList deleteKeys;

        protected int availableImageCount = 0;
        protected int currentBatchId = 1;

        public int availCount;
        public int queueCount;

        public string[] availKeyBuffer;
        public float[] availPriorityBuffer;

        DataToken[] queueKeyBuffer;
        public float[] queuePriorityBuffer;
        public string[] queueDebugBuffer;

        const int PHASE_IDLE = 0;
        const int PHASE_SETUP = 1;
        const int PHASE_SCAN_INPUT = 2;
        const int PHASE_FIND_DELETES = 3;
        const int PHASE_APPLY_DELETES = 4;
        const int PHASE_REBUILD = 5;
        const int PHASE_SORT = 6;
        const int PHASE_BUILD_QUEUES = 7;
        const int PHASE_FINISH = 8;

        int setImageLimit;
        bool batchRunning = false;
        int batchPhase = PHASE_IDLE;
        int batchCursor = 0;

        bool pendingCompletionQueued = false;
        IVRCImageDownload pendingCompletionResult;
        bool pendingCompletionError;

        VRCUrl[] syncUrls;
        float[] syncPriorities;
        int syncOffset;
        int syncLength;
        int syncEnd;
        int syncCount;

        public const int EVENT_SYNC_COMPLETE = EVENT_COUNT + 0;
        const int BATCH_EVENT_COUNT = EVENT_COUNT + 1;

        private void Start()
        {
            _EnsureInit();
        }

        protected override int EventCount => BATCH_EVENT_COUNT;

        protected override void _Init()
        {
            base._Init();

#if UNITY_ANDROID || UNITY_IOS
            setImageLimit = mobileImageLimit;
#else
            setImageLimit = imageLimit;
#endif

            imageData = new DataDictionary();
            imageDataPool = new DataList();
            imageRetries = new DataDictionary();

            requestQueue = new DataList();
            requestPriority = new DataList();

            imageKeys = new DataList();
            deleteKeys = new DataList();

            availKeyBuffer = new string[setImageLimit];
            availPriorityBuffer = new float[setImageLimit];

            queuePriorityBuffer = new float[setImageLimit];
            queueKeyBuffer = new DataToken[setImageLimit];
            queueDebugBuffer = new string[setImageLimit];

            if (maxImageRetries <= 0)
                maxImageRetries = int.MaxValue;
        }

        public bool _BatchSync(VRCUrl[] urls, float[] priorities)
        {
            return _BatchSync(urls, priorities, 0, urls.Length);
        }

        public bool _BatchSync(VRCUrl[] urls, float[] priorities, int offset, int length)
        {
            _EnsureInit();

            if (batchRunning)
                return false;

            syncUrls = urls;
            syncPriorities = priorities;
            syncOffset = offset;
            syncLength = length;

            _BeginBatchSync();

            return true;
        }

        public void _TryDownloadNextImage()
        {
            _DownloadNextImage();
        }

        void _BeginBatchSync()
        {
            syncCount = syncLength - syncOffset;
            syncEnd = syncOffset + syncLength;

            if (syncCount <= 0 || syncEnd > syncUrls.Length || syncUrls.Length != syncPriorities.Length)
            {
                _UpdateHandlers(EVENT_SYNC_COMPLETE);
                return;
            }

            batchRunning = true;
            batchPhase = PHASE_SETUP;
            batchCursor = 0;

            SendCustomEventDelayedFrames(nameof(_InternalProcessBatchSync), 1);
        }

        public void _InternalProcessBatchSync()
        {
            switch (batchPhase)
            {
                case PHASE_SETUP:
                    _PhaseSetup();
                    break;
                case PHASE_SCAN_INPUT:
                    _PhaseScanInput();
                    break;
                case PHASE_FIND_DELETES:
                    _PhaseFindDeletes();
                    break;
                case PHASE_APPLY_DELETES:
                    _PhaseApplyDeletes();
                    break;
                case PHASE_REBUILD:
                    _PhaseRebuild();
                    break;
                case PHASE_SORT:
                    _PhaseSort();
                    break;
                case PHASE_BUILD_QUEUES:
                    _PhaseBuildQueues();
                    break;
                case PHASE_FINISH:
                    _PhaseFinish();
                    return;
            }

            SendCustomEventDelayedFrames(nameof(_InternalProcessBatchSync), 1);
        }

        void _PhaseSetup()
        {
            currentBatchId += 1;

            deleteKeys.Clear();
            int imageKeyCount = imageKeys.Count;

            int minAvailBufferSize = Math.Max(setImageLimit, imageKeyCount);
            availKeyBuffer = (string[])UtilityTxl.ArrayMinSize(availKeyBuffer, minAvailBufferSize, typeof(string));
            availPriorityBuffer = (float[])UtilityTxl.ArrayMinSize(availPriorityBuffer, minAvailBufferSize, typeof(float));

            int minBufferSize = syncCount + imageKeyCount;
            queueKeyBuffer = (DataToken[])UtilityTxl.ArrayMinSize(queueKeyBuffer, minBufferSize, typeof(DataToken));
            queuePriorityBuffer = (float[])UtilityTxl.ArrayMinSize(queuePriorityBuffer, minBufferSize, typeof(float));
            queueDebugBuffer = (string[])UtilityTxl.ArrayMinSize(queueDebugBuffer, minBufferSize, typeof(string));

            batchCursor = syncOffset;
            batchPhase = PHASE_SCAN_INPUT;
        }

        void _PhaseScanInput()
        {
            int end = batchCursor + scanPerFrame;
            if (end > syncEnd)
                end = syncEnd;

            while (batchCursor < end)
            {
                VRCUrl url = syncUrls[batchCursor];

                if (url != null && url != VRCUrl.Empty)
                {
                    string key = url.Get();
                    float priority = syncPriorities[batchCursor];

                    if (!imageData.TryGetValue(key, out DataToken token))
                    {
                        int retries = imageRetries.TryGetValue(key, out var retryToken) ? retryToken.Int : 0;
                        if (retries < maxImageRetries)
                        {
                            DataDictionary info = _GetInfoObject();

                            info["url"] = new DataToken(url);
                            info["state"] = STATE_QUEUED;
                            info["priority"] = priority;
                            info["seen"] = currentBatchId;

                            imageData[key] = info;
                            imageKeys.Add(key);
                        }
                    }
                    else
                    {
                        DataDictionary info = token.DataDictionary;

                        info["priority"] = priority;
                        info["seen"] = currentBatchId;

                        int state = _GetImageStateOrDefault(info);
                        if (state != STATE_AVAILABLE && state != STATE_DOWNLOADING && state != STATE_ERROR)
                            info["state"] = STATE_QUEUED;
                        else if (state == STATE_ERROR)
                        {
                            int retries = imageRetries.TryGetValue(key, out var retryToken) ? retryToken.Int : 0;
                            if (retries < maxImageRetries)
                                info["state"] = STATE_QUEUED;
                        }
                    }
                }

                batchCursor++;
            }

            if (batchCursor >= syncEnd)
            {
                batchCursor = 0;
                batchPhase = PHASE_FIND_DELETES;
            }
        }

        void _PhaseFindDeletes()
        {
            int keyCount = imageKeys.Count;

            int end = batchCursor + scanPerFrame;
            if (end > keyCount)
                end = keyCount;

            while (batchCursor < end)
            {
                string key = imageKeys[batchCursor].String;

                if (imageData.TryGetValue(key, out DataToken token))
                {
                    DataDictionary info = token.DataDictionary;

                    if (info["seen"].Int != currentBatchId)
                    {
                        int state = _GetImageStateOrDefault(info);
                        if (state == STATE_QUEUED)
                            deleteKeys.Add(key);
                    }
                }

                batchCursor++;
            }

            if (batchCursor >= keyCount)
            {
                batchCursor = 0;
                batchPhase = PHASE_APPLY_DELETES;
            }
        }

        void _PhaseApplyDeletes()
        {
            int limit = deleteKeys.Count;

            int end = batchCursor + deletePerFrame;
            if (end > limit)
                end = limit;

            while (batchCursor < end)
            {
                DataToken key = deleteKeys[batchCursor];
                if (imageData.TryGetValue(key, out DataToken token))
                    _ReleaseInfoObject(token.DataDictionary);

                imageData.Remove(key);

                int idx = imageKeys.IndexOf(key);
                while (idx >= 0)
                {
                    imageKeys.RemoveAt(idx);
                    idx = imageKeys.IndexOf(key);
                }

                batchCursor++;
            }

            if (batchCursor >= deleteKeys.Count)
            {
                batchCursor = 0;
                batchPhase = PHASE_REBUILD;

                requestQueue.Clear();
                requestPriority.Clear();

                availCount = 0;
                queueCount = 0;
            }
        }

        void _PhaseRebuild()
        {
            int processed = 0;
            int keyCount = imageKeys.Count;

            while (batchCursor < keyCount && processed < rebuildPerFrame)
            {
                string key = imageKeys[batchCursor].String;

                if (imageData.TryGetValue(key, out DataToken token))
                {
                    DataDictionary info = token.DataDictionary;

                    int state = _GetImageStateOrDefault(info);
                    float priority = _GetImagePriorityOrDefault(info);

                    if (state == STATE_AVAILABLE)
                    {
                        availKeyBuffer[availCount] = key;
                        availPriorityBuffer[availCount] = priority;
                        availCount++;
                    }
                    else if (state == STATE_QUEUED)
                    {
                        queueKeyBuffer[queueCount] = info["url"];
                        queuePriorityBuffer[queueCount] = priority;
                        queueCount++;
                    }
                }

                batchCursor++;
                processed++;
            }

            if (batchCursor >= keyCount)
            {
                batchCursor = 0;
                batchPhase = PHASE_SORT;
            }
        }

        void _PhaseSort()
        {
            Array.Sort((Array)availPriorityBuffer, (Array)availKeyBuffer, 0, availCount);
            Array.Sort((Array)queuePriorityBuffer, (Array)queueKeyBuffer, 0, queueCount);

            availImageKeys.Clear();
            availImagePriority.Clear();

            availableImageCount = availCount;

            batchPhase = PHASE_BUILD_QUEUES;
            batchCursor = 0;
        }

        void _PhaseBuildQueues()
        {
            int processed = 0;

            while (batchCursor < queueCount && processed < queueBuildPerFrame)
            {
                queueDebugBuffer[batchCursor] = ((VRCUrl)queueKeyBuffer[batchCursor].Reference).Get();

                requestQueue.Add(queueKeyBuffer[batchCursor]);
                requestPriority.Add(queuePriorityBuffer[batchCursor]);

                batchCursor++;
                processed++;
            }

            while (availImageKeys.Count < availCount && processed < queueBuildPerFrame)
            {
                int i = availImageKeys.Count;

                availImageKeys.Add(availKeyBuffer[i]);
                availImagePriority.Add(availPriorityBuffer[i]);

                processed++;
            }

            if (batchCursor >= queueCount && availImageKeys.Count >= availCount)
                batchPhase = PHASE_FINISH;
        }

        void _PhaseFinish()
        {
            batchRunning = false;

            if (pendingCompletionQueued)
            {
                pendingCompletionQueued = false;
                _ProcessDownloadCompleted(pendingCompletionResult, pendingCompletionError);
                pendingCompletionResult = null;
            }

            _UpdateHandlers(EVENT_SYNC_COMPLETE);

            _DownloadNextImage();
        }

        public override bool _TryGetNextDownload(out VRCUrl url)
        {
            url = null;

            while (requestQueue.Count > 0)
            {
                VRCUrl candidate = (VRCUrl)requestQueue[0].Reference;
                float priority = requestPriority[0].Float;

                requestQueue.RemoveAt(0);
                requestPriority.RemoveAt(0);

                if (candidate == null || candidate.Get() == "")
                    continue;

                string urlstr = candidate.Get();
                if (!imageData.TryGetValue(urlstr, out var infoToken))
                    continue;

                DataDictionary infoObj = infoToken.DataDictionary;

                int state = _GetImageStateOrDefault(infoObj);
                if (state != STATE_QUEUED)
                    continue;

                if (availableImageCount >= setImageLimit && priority >= availImagePriority[availableImageCount - 1].Float)
                    continue;

                url = candidate;
                return true;
            }

            return false;
        }

        public override void _OnDownloadStarted(VRCUrl url, IVRCImageDownload download)
        {
            string urlstr = url.Get();
            if (!imageData.TryGetValue(urlstr, out var infoToken))
                return;

            DataDictionary infoObj = infoToken.DataDictionary;
            infoObj["state"] = STATE_DOWNLOADING;

            if (infoObj.TryGetValue("image", out var imageToken))
                infoObj["prevImage"] = imageToken;
            else
                infoObj.Remove("prevImage");

            infoObj["image"] = new DataToken(download);
        }

        public override void _OnDownloadCompleted(IVRCImageDownload result, bool error)
        {
            if (batchRunning)
            {
                pendingCompletionQueued = true;
                pendingCompletionResult = result;
                pendingCompletionError = error;
                return;
            }

            _ProcessDownloadCompleted(result, error);
        }

        void _ProcessDownloadCompleted(IVRCImageDownload result, bool error)
        {
            string urlstr = result.Url.Get();
            if (usingDebug) _DebugLog($"Download complete {urlstr}, error={error}");
            if (!imageData.TryGetValue(urlstr, out var infoToken))
                return;

            DataDictionary infoObj = infoToken.DataDictionary;

            if (!error && result.State == VRCImageDownloadState.Complete)
            {
                int state = _GetImageStateOrDefault(infoObj);
                if (state != STATE_AVAILABLE)
                {
                    infoObj["state"] = STATE_AVAILABLE;

                    availableImageCount++;
                    _InsertAvailable(urlstr, _GetImagePriorityOrDefault(infoObj));
                }

                imageRetries.Remove(urlstr);
            }
            else
            {
                infoObj["state"] = STATE_ERROR;

                int retries = imageRetries.TryGetValue(urlstr, out var retryToken) ? retryToken.Int : 0;
                imageRetries[urlstr] = retries + 1;

                if (usingDebug) _DebugLog($"Download error {urlstr}, retry {retries + 1}/{maxImageRetries}");
            }

            if (infoObj.TryGetValue("prevImage", out var prevToken))
            {
                IVRCImageDownload prev = (IVRCImageDownload)prevToken.Reference;
                if (prev != null)
                    prev.Dispose();

                infoObj.Remove("prevImage");
            }

            _EvictOverLimit();
        }

        public override bool _ShouldDownloadNextImage()
        {
            return base._ShouldDownloadNextImage() && !batchRunning;
        }

        void _EvictOverLimit()
        {
            if (setImageLimit <= 0)
                return;

            while (availableImageCount > setImageLimit)
            {
                int last = availImageKeys.Count - 1;
                if (last < 0)
                    return;

                string key = availImageKeys[last].String;
                if (!imageData.TryGetValue(key, out var infoToken))
                {
                    _RemoveAvailable(last);
                    availableImageCount--;

                    imageKeys.Remove(key);
                    continue;
                }

                DataDictionary infoObj = infoToken.DataDictionary;
                if (usingDebug)
                {
                    if (infoObj.TryGetValue("url", out DataToken url))
                        _DebugLog($"Evicting record for URL {url.Reference}");
                    else
                        _DebugLog("Evicting record for unknown URL");
                }

                if (infoObj.TryGetValue("image", out var imageToken))
                {
                    IVRCImageDownload image = (IVRCImageDownload)imageToken.Reference;
                    if (image != null)
                        _DisposeImage(image);
                }

                _RemoveAvailable(last);
                availableImageCount--;

                _ReleaseInfoObject(infoObj);
                imageData.Remove(key);
                imageKeys.Remove(key);
            }
        }

        DataDictionary _GetInfoObject()
        {
            int poolCount = imageDataPool.Count;
            if (poolCount > 0)
            {
                DataDictionary obj = imageDataPool[poolCount - 1].DataDictionary;
                imageDataPool.RemoveAt(poolCount - 1);
                return obj;
            }

            return new DataDictionary();
        }

        void _ReleaseInfoObject(DataDictionary obj)
        {
            if (obj == null)
                return;

            if (usingDebug)
            {
                if (obj.TryGetValue("url", out DataToken url))
                    _DebugLog($"Retiring record for URL {url.Reference}");
                else
                    _DebugLog("Retiring record for unknown URL");
            }

            obj.Clear();

            imageDataPool.Add(obj);
        }
    }
}