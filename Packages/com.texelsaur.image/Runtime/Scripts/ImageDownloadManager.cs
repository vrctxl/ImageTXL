using UdonSharp;
using UnityEngine;
using VRC.SDK3.Data;
using VRC.SDK3.Image;
using VRC.SDKBase;
using VRC.Udon.Common.Interfaces;

namespace Texel
{
    public abstract class ImageDownloadManager : EventBase
    {
        [SerializeField] protected internal DebugLog debugLog;
        [SerializeField] protected internal bool vrcLogging = false;

        [SerializeField] protected ImageDownloadManager upstreamManager;
        [SerializeField] protected bool enableMipMaps = false;

        protected VRCImageDownloader imageDownloader;
        protected TextureInfo defaultInfo;

        protected bool pendingDownload = false;
        protected bool usingDebug = false;

        protected IVRCImageDownload dispatchDownload;

        protected DataList availImageKeys;
        protected DataList availImagePriority;

        protected const int STATE_UNKNOWN = 0;
        protected const int STATE_QUEUED = 1;
        protected const int STATE_DOWNLOADING = 2;
        protected const int STATE_AVAILABLE = 3;
        protected const int STATE_ERROR = 4;

        public const int EVENT_IMAGE_DOWNLOADED = 0;
        public const int EVENT_IMAGE_ERROR = 1;
        public const int EVENT_IMAGE_DISPOSED = 2;
        public const int EVENT_NEXT_IMAGE = 3;
        protected const int EVENT_COUNT = 4;

        protected override int EventCount => EVENT_COUNT;

        protected override void _Init()
        {
            usingDebug = vrcLogging || debugLog;

            imageDownloader = new VRCImageDownloader();

            defaultInfo = new TextureInfo();
            defaultInfo.GenerateMipMaps = enableMipMaps;
            defaultInfo.WrapModeU = TextureWrapMode.Repeat;
            defaultInfo.WrapModeV = TextureWrapMode.Repeat;
            defaultInfo.WrapModeW = TextureWrapMode.Repeat;

            availImageKeys = new DataList();
            availImagePriority = new DataList();

            if (upstreamManager)
                upstreamManager._Register(EVENT_NEXT_IMAGE, this, nameof(_InternalOnUpstreamNextImage));
        }

        private void OnDestroy()
        {
            if (imageDownloader != null)
            {
                imageDownloader.Dispose();
                imageDownloader = null;
            }
        }

        public virtual VRCUrl CurrentUrl
        {
            get
            {
                if (dispatchDownload == null)
                    return null;

                return dispatchDownload.Url;
            }
        }

        public virtual Texture2D CurrentImage
        {
            get
            {
                if (dispatchDownload == null || dispatchDownload.State != VRCImageDownloadState.Complete)
                    return null;

                return dispatchDownload.Result;
            }
        }

        public virtual VRCImageDownloadError CurrentError
        {
            get
            {
                if (dispatchDownload == null)
                    return VRCImageDownloadError.Unknown;

                return dispatchDownload.Error;
            }
        }

        public virtual VRCImageDownloadState CurrentDownloadState
        {
            get
            {
                if (dispatchDownload == null)
                    return VRCImageDownloadState.Unknown;

                return dispatchDownload.State;
            }
        }

        public abstract bool _TryGetNextDownload(out VRCUrl url);

        public abstract void _OnDownloadStarted(VRCUrl url, IVRCImageDownload download);
        public abstract void _OnDownloadCompleted(IVRCImageDownload download, bool error);

        public virtual bool _ShouldDownloadNextImage()
        {
            if (pendingDownload)
                return false;

            if (upstreamManager && !upstreamManager._ShouldDownloadNextImage())
                return false;

            return true;
        }

        public void _InternalOnUpstreamNextImage()
        {
            _DownloadNextImage();
        }

        protected void _DownloadNextImage()
        {
            if (pendingDownload)
                return;

            // Prioritize downloads from upstream manager
            if (upstreamManager != null && upstreamManager._ShouldDownloadNextImage() && upstreamManager._TryGetNextDownload(out VRCUrl url))
            {
                upstreamManager._StartDownload(url);
                return;
            }

            if (_ShouldDownloadNextImage() && _TryGetNextDownload(out url))
            {
                _StartDownload(url);
                return;
            }

            _UpdateHandlers(EVENT_NEXT_IMAGE);
        }

        public void _StartDownload(VRCUrl url)
        {
            if (url == null || url == VRCUrl.Empty)
                return;

            pendingDownload = true;
            IVRCImageDownload download = imageDownloader.DownloadImage(url, null, (IUdonEventReceiver)this, defaultInfo);

            if (usingDebug) _DebugLog($"Downloading Image: {url.Get()}");

            _OnDownloadStarted(url, download);
        }

        public override void OnImageLoadSuccess(IVRCImageDownload result)
        {
            if (usingDebug) _DebugLog($"Image loaded: url={result.Url.Get()}, size={result.SizeInMemoryBytes}, state={result.State}, texture={result.Result}");

            _HandleDownloadComplete(result, false);

            dispatchDownload = result;

            _UpdateHandlers(EVENT_IMAGE_DOWNLOADED);
            _UpdateHandlers(EVENT_NEXT_IMAGE);
        }

        public override void OnImageLoadError(IVRCImageDownload result)
        {
            if (usingDebug) _DebugLog($"Image load error: url={result.Url.Get()}, error={result.Error}, state={result.State}");

            _HandleDownloadComplete(result, true);

            dispatchDownload = result;

            _UpdateHandlers(EVENT_IMAGE_ERROR);
            _UpdateHandlers(EVENT_NEXT_IMAGE);
        }

        void _HandleDownloadComplete(IVRCImageDownload result, bool error)
        {
            pendingDownload = false;
            dispatchDownload = result;

            _OnDownloadCompleted(result, error);

            if (_ShouldDownloadNextImage())
                _DownloadNextImage();
        }

        protected void _DisposeImage(IVRCImageDownload image)
        {
            if (image == null)
                return;

            if (usingDebug) _DebugLog($"Disposing image: url={image.Url.Get()}");

            dispatchDownload = image;
            _UpdateHandlers(EVENT_IMAGE_DISPOSED);

            image.Dispose();
        }

        protected void _InsertAvailable(string key, float priority)
        {
            _InsertAvailable(new DataToken(key), priority);
        }

        protected void _InsertAvailable(DataToken key, float priority)
        {
            int index = _FindFirstGreater(availImagePriority, priority);

            availImageKeys.Insert(index, key);
            availImagePriority.Insert(index, priority);
        }

        protected void _RemoveAvailable(string key)
        {
            int index = availImageKeys.IndexOf(new DataToken(key));
            _RemoveAvailable(index);
        }

        protected void _RemoveAvailable(int index)
        {
            if (index > -1)
            {
                availImageKeys.RemoveAt(index);
                availImagePriority.RemoveAt(index);
            }
        }

        static protected int _FindFirstGreater(DataList list, float x)
        {
            int lo = 0;
            int hi = list.Count;

            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                float v = list[mid].Float;

                if (v <= x)
                    lo = mid + 1;
                else
                    hi = mid;
            }

            return lo;
        }

        static protected int _FindFirstGreaterOrEqual(DataList list, float x)
        {
            int lo = 0;
            int hi = list.Count;

            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                float v = list[mid].Float;

                if (v < x)
                    lo = mid + 1;
                else
                    hi = mid;
            }

            return lo;
        }

        protected int _GetImageStateOrDefault(DataDictionary infoObj)
        {
            if (infoObj.TryGetValue("state", out var token))
                return token.Int;

            return STATE_UNKNOWN;
        }

        protected float _GetImagePriorityOrDefault(DataDictionary infoObj)
        {
            if (infoObj.TryGetValue("priority", out var pToken))
                return pToken.Float;

            return 0;
        }

        protected void _DebugLog(string message)
        {
            if (vrcLogging)
                Debug.Log("[ImageDownloadManager] " + message);

            if (Utilities.IsValid(debugLog))
                debugLog._Write("ImageDownloadManager", message);
        }
    }
}
