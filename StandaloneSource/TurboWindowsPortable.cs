using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace TurboCore
{
    /// <summary>
    /// The windows are laid out in pixels for a display without scaling. This enlarges a finished window for the
    /// display it opens on, text and positions alike, and keeps it within the part of the screen the taskbar leaves.
    /// </summary>
    public static class WindowFit
    {
        /// <summary>How much Windows enlarges text for this program: 1.5 at 150%.</summary>
        private static float TextScale()
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiY / 96f;
        }

        /// <summary>The size the user wants: Windows' display scaling, or TURBOREMOTE_UI_SCALE (e.g. "1.25").</summary>
        private static float Wanted(float textScale)
        {
            float own;
            string custom = Environment.GetEnvironmentVariable("TURBOREMOTE_UI_SCALE");
            return float.TryParse(custom, NumberStyles.Float, CultureInfo.InvariantCulture, out own) && own >= 0.5f && own <= 4f ? own : textScale;
        }

        /// <summary>
        /// Call it at the end of a window's constructor; returns the factor for positions set later on. A window of
        /// fixed size gets a smaller factor when it would not fit; a resizable one just opens smaller.
        /// </summary>
        /// <param name="tallest">The greatest height the client area will need, when it changes later.</param>
        public static float Apply(Form form, int tallest = 0)
        {
            Rectangle room = Screen.FromPoint(Cursor.Position).WorkingArea;
            Size border = form.Size - form.ClientSize;
            float text = TextScale(), factor = Wanted(text);
            bool resizable = form.FormBorderStyle == FormBorderStyle.Sizable;
            if (!resizable)
            {
                factor = Math.Min(factor, (room.Height - border.Height) / (float)Math.Max(tallest, form.ClientSize.Height));
                factor = Math.Min(factor, (room.Width - border.Width) / (float)form.ClientSize.Width);
            }

            form.AutoScaleMode = AutoScaleMode.None;
            form.SuspendLayout();
            // Windows has enlarged the text already; correct it when this window gets another factor.
            if (Math.Abs(factor / text - 1) > 0.01f)
            {
                List<KeyValuePair<Control, Font>> fonts = new List<KeyValuePair<Control, Font>>();
                CollectFonts(form, fonts);
                foreach (KeyValuePair<Control, Font> f in fonts) f.Key.Font = new Font(f.Value.FontFamily, f.Value.SizeInPoints * factor / text, f.Value.Style);
            }
            if (Math.Abs(factor - 1) > 0.01f)
            {
                form.Scale(new SizeF(factor, factor));
                ScaleColumns(form, factor);
            }
            form.ResumeLayout(true);
            if (resizable) form.Size = new Size(Math.Min(form.Width, room.Width), Math.Min(form.Height, room.Height));
            return factor;
        }

        private static void CollectFonts(Control c, List<KeyValuePair<Control, Font>> fonts)
        {
            fonts.Add(new KeyValuePair<Control, Font>(c, c.Font));
            foreach (Control child in c.Controls) CollectFonts(child, fonts);
        }

        private static void ScaleColumns(Control c, float factor)
        {
            ListView list = c as ListView;
            if (list != null) foreach (ColumnHeader column in list.Columns) column.Width = (int)(column.Width * factor);
            foreach (Control child in c.Controls) ScaleColumns(child, factor);
        }

        /// <summary>Moves a window that has grown up again, so that its lower edge stays above the taskbar.</summary>
        public static void KeepOnScreen(Form form)
        {
            if (!form.Visible) return;
            Rectangle room = Screen.FromControl(form).WorkingArea;
            if (form.Bottom > room.Bottom) form.Top = Math.Max(room.Top, room.Bottom - form.Height);
        }
    }
}
