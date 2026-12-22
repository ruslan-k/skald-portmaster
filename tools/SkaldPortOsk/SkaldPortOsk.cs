using System;
using UnityEngine;

namespace SkaldPort
{
    public static class SkaldPortOsk
    {
        private const ulong ReinforcementPackGogId = 1214557486UL;

        private static object _activePopup;
        private static TouchScreenKeyboard _kb;
        private static bool _openedForPopup;
        private static int _cooldownFrames;

        public static bool IsDlcInstalled(ulong productId)
        {
            if (productId != ReinforcementPackGogId)
                return false;
            return string.Equals(
                Environment.GetEnvironmentVariable("SKALD_DLC_REINFORCEMENT"),
                "1",
                StringComparison.Ordinal);
        }

        /// <summary>
        /// Opens and synchronizes ua_host's native TouchScreenKeyboard with a SKALD text popup.
        /// Returns true while the OSK is active (or cooling down after close) so the popup skips
        /// Input.inputString / Enter handling and never doubles text.
        /// </summary>
        public static bool Sync(object popup, ref string text, int maxLength)
        {
            if (!TouchScreenKeyboard.isSupported)
                return false;

            if (!ReferenceEquals(_activePopup, popup))
            {
                _activePopup = popup;
                _openedForPopup = false;
                _kb = null;
                _cooldownFrames = 0;
            }

            int limit = maxLength > 0 ? maxLength : 32;

            if (!_openedForPopup)
            {
                _openedForPopup = true;
                _kb = TouchScreenKeyboard.Open(
                    text ?? string.Empty,
                    TouchScreenKeyboardType.Default,
                    false, false, false, false,
                    string.Empty,
                    limit);
                return _kb != null;
            }

            if (_kb != null)
            {
                var status = _kb.status;
                if (status == TouchScreenKeyboard.Status.Visible ||
                    status == TouchScreenKeyboard.Status.Done)
                {
                    string t = _kb.text ?? string.Empty;
                    if (t.Length > limit)
                        t = t.Substring(0, limit);
                    text = t;
                }

                if (status != TouchScreenKeyboard.Status.Visible)
                {
                    _kb = null;
                    _cooldownFrames = 3;
                }
                return true;
            }

            if (_cooldownFrames > 0)
            {
                _cooldownFrames--;
                return true;
            }

            // Allow reopening the on-screen keyboard with X (JoystickButton2) or F12
            if (Input.GetKeyDown(KeyCode.JoystickButton2) || Input.GetKeyDown(KeyCode.F12))
            {
                _kb = TouchScreenKeyboard.Open(
                    text ?? string.Empty,
                    TouchScreenKeyboardType.Default,
                    false, false, false, false,
                    string.Empty,
                    limit);
                return _kb != null;
            }

            return false;
        }
    }
}
