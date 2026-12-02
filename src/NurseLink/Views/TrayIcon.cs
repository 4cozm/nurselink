using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace NurseLink.Views;

/// <summary>
/// 작업표시줄 오른쪽 아래(시계 옆) 알림 영역 아이콘.
/// 보드 창을 닫아도 앱은 여기서 계속 실행되며, 미확인 업무가 있으면 빨간 점이 붙습니다.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Icon _normal = CreateIcon(alert: false);
    private readonly Icon _alert = CreateIcon(alert: true);
    private bool _hintShown;

    public TrayIcon(Action open, Action settings, Action voiceTest, Action exit)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("보드 열기", null, (_, _) => open());
        menu.Items.Add("입력 설정", null, (_, _) => settings());
        menu.Items.Add("음성 테스트 (디버그)", null, (_, _) => voiceTest());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("NurseLink 종료", null, (_, _) => exit());

        _icon = new Forms.NotifyIcon
        {
            Icon = _normal,
            Text = "NurseLink",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) open();
        };
    }

    public void SetStatus(string text, bool hasUnread)
    {
        _icon.Text = text.Length > 63 ? text[..63] : text; // 알림 영역 툴팁 길이 제한
        _icon.Icon = hasUnread ? _alert : _normal;
    }

    /// <summary>창을 처음 닫았을 때 한 번만 "계속 실행 중" 안내</summary>
    public void ShowRunningHintOnce()
    {
        if (_hintShown) return;
        _hintShown = true;
        _icon.ShowBalloonTip(4000, "NurseLink 실행 중",
            "창을 닫아도 업무 알림은 계속 받아요. 시계 옆 아이콘을 눌러 다시 열 수 있어요.", Forms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _normal.Dispose();
        _alert.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private static Icon CreateIcon(bool alert)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(0x4F, 0x46, 0xE5));
            g.FillEllipse(bg, 1, 1, 30, 30);
            using var font = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("N", font, Brushes.White, new RectangleF(0, 1, 32, 32), format);
            if (alert)
            {
                using var red = new SolidBrush(Color.FromArgb(0xEF, 0x44, 0x44));
                g.FillEllipse(Brushes.White, 18, 0, 14, 14);
                g.FillEllipse(red, 20, 2, 10, 10);
            }
        }

        var handle = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(handle).Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }
}
