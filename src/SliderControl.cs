using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MonitorBrightness
{
    public sealed class BrightnessSlider : Control
    {
        private int _value = 50;
        private bool _dragging;
        private bool _hovered;

        public event EventHandler ValueChanged;

        public bool IsDragging
        {
            get { return _dragging; }
        }

        public int Value
        {
            get { return _value; }
            set
            {
                int clamped = value < 0 ? 0 : (value > 100 ? 100 : value);
                if (_value != clamped)
                {
                    _value = clamped;
                    Invalidate();
                }
            }
        }

        public Color AccentColor { get; set; }
        public Color TrackColor { get; set; }

        public BrightnessSlider()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.Selectable,
                true);

            Height = 30;
            Cursor = Cursors.Hand;
            AccentColor = Color.FromArgb(96, 205, 255);
            TrackColor = Color.FromArgb(56, 59, 68);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            int padX = 11;
            int trackHeight = 6;
            int trackWidth = Math.Max(20, Width - padX * 2);
            int trackY = (Height - trackHeight) / 2;

            using (GraphicsPath trackPath = RoundedRect(new RectangleF(padX, trackY, trackWidth, trackHeight), trackHeight / 2f))
            using (var trackBrush = new SolidBrush(TrackColor))
            {
                g.FillPath(trackBrush, trackPath);
            }

            float ratio = _value / 100f;
            float fillWidth = Math.Max(0f, trackWidth * ratio);
            if (fillWidth > 1f)
            {
                float r = Math.Min(trackHeight / 2f, fillWidth / 2f);
                using (GraphicsPath fillPath = RoundedRect(new RectangleF(padX, trackY, fillWidth, trackHeight), r))
                using (var fillBrush = new SolidBrush(AccentColor))
                {
                    g.FillPath(fillBrush, fillPath);
                }
            }

            float thumbX = padX + fillWidth;
            float thumbY = Height / 2f;
            float outerRadius = _dragging ? 9.5f : (_hovered ? 9f : 8f);

            if (_hovered || _dragging)
            {
                float haloR = outerRadius + 4f;
                using (var haloBrush = new SolidBrush(Color.FromArgb(45, AccentColor)))
                {
                    g.FillEllipse(haloBrush, thumbX - haloR, thumbY - haloR, haloR * 2f, haloR * 2f);
                }
            }

            using (var shadowBrush = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
            {
                g.FillEllipse(shadowBrush, thumbX - outerRadius, thumbY - outerRadius + 1f, outerRadius * 2f, outerRadius * 2f);
            }

            using (var outerBrush = new SolidBrush(Color.FromArgb(245, 247, 250)))
            {
                g.FillEllipse(outerBrush, thumbX - outerRadius, thumbY - outerRadius, outerRadius * 2f, outerRadius * 2f);
            }

            float innerRadius = _dragging ? 4.2f : 3.5f;
            using (var innerBrush = new SolidBrush(AccentColor))
            {
                g.FillEllipse(innerBrush, thumbX - innerRadius, thumbY - innerRadius, innerRadius * 2f, innerRadius * 2f);
            }

            if (Focused)
            {
                using (var focusPen = new Pen(Color.FromArgb(120, AccentColor), 1f))
                {
                    focusPen.DashStyle = DashStyle.Dot;
                    g.DrawRectangle(focusPen, 1, 1, Width - 3, Height - 3);
                }
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hovered = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                Focus();
                _dragging = true;
                Capture = true;
                UpdateFromMouseX(e.X);
                Invalidate();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
            {
                UpdateFromMouseX(e.X);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragging && e.Button == MouseButtons.Left)
            {
                _dragging = false;
                Capture = false;
                Invalidate();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            int step = e.Delta > 0 ? 5 : -5;
            SetValueAndNotify(_value + step);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            Keys k = keyData & Keys.KeyCode;
            if (k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || k == Keys.Home || k == Keys.End)
            {
                return true;
            }
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            int step = e.Shift ? 5 : 2;
            switch (e.KeyCode)
            {
                case Keys.Right:
                case Keys.Up:
                    SetValueAndNotify(_value + step);
                    e.Handled = true;
                    break;
                case Keys.Left:
                case Keys.Down:
                    SetValueAndNotify(_value - step);
                    e.Handled = true;
                    break;
                case Keys.Home:
                    SetValueAndNotify(0);
                    e.Handled = true;
                    break;
                case Keys.End:
                    SetValueAndNotify(100);
                    e.Handled = true;
                    break;
            }
        }

        private void UpdateFromMouseX(int x)
        {
            int padX = 11;
            int trackWidth = Math.Max(1, Width - padX * 2);
            double ratio = (double)(x - padX) / trackWidth;
            if (ratio < 0.0) ratio = 0.0;
            if (ratio > 1.0) ratio = 1.0;
            int newVal = (int)Math.Round(ratio * 100.0);
            SetValueAndNotify(newVal);
        }

        private void SetValueAndNotify(int newValue)
        {
            int clamped = newValue < 0 ? 0 : (newValue > 100 ? 100 : newValue);
            if (clamped != _value)
            {
                _value = clamped;
                Invalidate();
                var handler = ValueChanged;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            }
        }

        private static GraphicsPath RoundedRect(RectangleF rect, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2f;
            if (d <= 0.1f)
            {
                path.AddRectangle(rect);
                return path;
            }
            if (d > rect.Width) d = rect.Width;
            if (d > rect.Height) d = rect.Height;

            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
