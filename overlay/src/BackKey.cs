namespace Doorbell
{
    /// <summary>
    /// Return (XF86Back) closes the popup when the key comes up, not when it goes down, as Vetro's launcher and number pad do
    /// (andrearicci93/vetro dock/src/Core/BackRelease.cs, issue #284): closed on the press, the rest of the key went to the app
    /// underneath, and YouTube left the video it was playing. A release that never arrives closes it after a limit.
    /// </summary>
    internal sealed class BackKey
    {
        public const double LimitSeconds = 1.5;
        private double _since = -1;

        public bool Pending { get { return _since >= 0; } }

        /// <summary>Return on a Samsung remote; Escape for a keyboard (and for trying the window on a desktop).</summary>
        public static bool Closes(string key) { return key == "XF86Back" || key == "Escape"; }

        /// <summary>A key went down. True when it is Return: wait for it to come up (a repeat while waiting changes nothing).</summary>
        public bool Down(string key, double now)
        {
            if (!Closes(key)) return false;
            if (_since < 0) _since = now;
            return true;
        }

        /// <summary>A key came up. True: close now.</summary>
        public bool Up(string key)
        {
            if (_since < 0 || !Closes(key)) return false;
            _since = -1;
            return true;
        }

        /// <summary>True when Return went down and its release has not come within the limit.</summary>
        public bool Overdue(double now)
        {
            if (_since < 0 || now - _since < LimitSeconds) return false;
            _since = -1;
            return true;
        }
    }
}
