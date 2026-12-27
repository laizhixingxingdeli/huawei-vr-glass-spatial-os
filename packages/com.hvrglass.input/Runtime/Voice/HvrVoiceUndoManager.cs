using System;
using UnityEngine;

namespace HvrGlass.Input
{
    /// <summary>
    /// 语音控机 8 秒“撤销后悔药”管理器：
    /// 记录最近一次语音修改参数/模式的快照回滚闭包，支持 8 秒内说“撤销/还原刚才”或点击微胶囊上的撤销按钮秒回退。
    /// </summary>
    public sealed class HvrVoiceUndoManager
    {
        private const float DefaultExpirySeconds = 8.0f;

        private string _description = string.Empty;
        private Action _undoAction;
        private float _recordedUnscaledTime = -100f;
        private float _expirySeconds = DefaultExpirySeconds;

        public bool HasPendingUndo =>
            _undoAction != null && (Time.unscaledTime - _recordedUnscaledTime) <= _expirySeconds;

        public string PendingDescription => HasPendingUndo ? _description : string.Empty;

        public void Record(string description, Action undoAction, float expirySeconds = DefaultExpirySeconds)
        {
            if (undoAction == null) return;
            _description = description ?? "上一步操作";
            _undoAction = undoAction;
            _recordedUnscaledTime = Time.unscaledTime;
            _expirySeconds = Mathf.Clamp(expirySeconds, 2f, 30f);
        }

        public bool TryUndo(out string undoneDescription)
        {
            if (!HasPendingUndo)
            {
                undoneDescription = string.Empty;
                return false;
            }

            Action act = _undoAction;
            undoneDescription = _description;
            Clear();

            try
            {
                act?.Invoke();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Clear()
        {
            _description = string.Empty;
            _undoAction = null;
            _recordedUnscaledTime = -100f;
        }
    }
}
