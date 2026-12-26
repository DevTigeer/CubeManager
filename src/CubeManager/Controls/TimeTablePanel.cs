using System.Drawing;
using System.Drawing.Drawing2D;
using CubeManager.Core.Helpers;
using CubeManager.Core.Models;
using CubeManager.Helpers;

namespace CubeManager.Controls;

/// <summary>
/// 주간 타임테이블 — #2D3047 색상 가이드 적용.
/// 배경: MainDark(#1E2335), 헤더: Main(#2D3047), 표 영역: TableBg(#F0F0F0)
/// 블록: 직원별 색상 + 보색(#F18A3D) 선택 바
/// 모든 폰트 Bold.
/// </summary>
public class TimeTablePanel : Panel
{
    private List<Schedule> _schedules = [];
    private DateTime _weekStart;
    private DateTime _weekEnd;
    private readonly TimeTablePainter _painter = new();
    private ContextMenuStrip? _blockMenu;
    private const int HeaderHeight = TimeTablePainter.HeaderHeight;
    private const int TimeColWidth = TimeTablePainter.TimeColWidth;

    public event EventHandler<ScheduleBlockClickEventArgs>? BlockClicked;
    public event EventHandler<ScheduleBlockClickEventArgs>? BlockEditRequested;
    public event EventHandler<EmptyCellClickEventArgs>? EmptyCellDoubleClicked;

    public TimeTablePanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);
        BackColor = ColorPalette.Surface;
    }

    public void SetData(IEnumerable<Schedule> schedules, DateTime weekStart, DateTime weekEnd, HashSet<string>? holidayDates = null)
    {
        _schedules = schedules.ToList();
        _weekStart = weekStart;
        _weekEnd = weekEnd;
        _painter.SetData(_schedules, weekStart, weekEnd, holidayDates);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        _painter.Render(e.Graphics, Width, Height);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Right) return;

        var (dayIdx, slotIdx) = HitTest(e.Location);
        if (dayIdx < 0 || slotIdx < 0) return;

        var hits = FindSchedulesAt(dayIdx, slotIdx);
        if (hits.Count > 0) ShowBlockMenu(hits, dayIdx, slotIdx, e.Location);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left) return;

        var (dayIdx, slotIdx) = HitTest(e.Location);
        if (dayIdx < 0 || slotIdx < 0) return;

        var hits = FindSchedulesAt(dayIdx, slotIdx);
        if (hits.Count > 1)
            ShowBlockMenu(hits, dayIdx, slotIdx, e.Location); // 여러 명이면 누구인지 먼저 고르게 함
        else if (hits.Count == 1)
            BlockClicked?.Invoke(this, new ScheduleBlockClickEventArgs(hits[0]));
        else
            EmptyCellDoubleClicked?.Invoke(this,
                new EmptyCellClickEventArgs(_weekStart.AddDays(dayIdx), TimeHelper.TimeSlots[slotIdx]));
    }

    /// <summary>해당 칸에 근무 중인 모든 스케줄. 범위 판정은 TimeTablePainter 의 블록 그리기와 동일.</summary>
    private List<Schedule> FindSchedulesAt(int dayIdx, int slotIdx)
    {
        var date = _weekStart.AddDays(dayIdx).ToString("yyyy-MM-dd");
        return _schedules.Where(s =>
        {
            if (s.WorkDate != date) return false;
            var start = Array.IndexOf(TimeHelper.TimeSlots, s.StartTime);
            var end = Array.IndexOf(TimeHelper.TimeSlots, s.EndTime);
            if (start < 0 || end < 0) return false;
            if (end <= start) end = TimeHelper.TimeSlots.Length - 1;
            return start <= slotIdx && end > slotIdx;
        }).ToList();
    }

    /// <summary>그 시간에 근무하는 직원을 한 명씩 나열해 삭제/변경 대상을 고르는 메뉴</summary>
    private void ShowBlockMenu(List<Schedule> hits, int dayIdx, int slotIdx, Point location)
    {
        _blockMenu?.Dispose();
        _blockMenu = new ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer { RoundedEdges = false },
            ShowImageMargin = false,
            BackColor = ColorPalette.Card,
            ForeColor = ColorPalette.Text,
            Font = DesignTokens.FontBody
        };

        var date = _weekStart.AddDays(dayIdx);
        _blockMenu.Items.Add(new ToolStripLabel(
            $"{date:M/d}({"일월화수목금토"[(int)date.DayOfWeek]}) {TimeHelper.TimeSlots[slotIdx]} 근무 {hits.Count}명")
        {
            ForeColor = ColorPalette.TextSecondary, Font = DesignTokens.FontBodySmall
        });
        _blockMenu.Items.Add(new ToolStripSeparator());

        foreach (var s in hits)
        {
            var item = new ToolStripMenuItem($"{NameOf(s)} 삭제   {s.StartTime}~{s.EndTime}")
            {
                ForeColor = ControlPaint.Light(ColorPalette.Danger, 1.2f)
            };
            item.Click += (_, _) => BlockClicked?.Invoke(this, new ScheduleBlockClickEventArgs(s));
            _blockMenu.Items.Add(item);
        }

        _blockMenu.Items.Add(new ToolStripSeparator());
        foreach (var s in hits)
        {
            var item = new ToolStripMenuItem($"{NameOf(s)} → 다른 직원으로 변경");
            item.Click += (_, _) => BlockEditRequested?.Invoke(this, new ScheduleBlockClickEventArgs(s));
            _blockMenu.Items.Add(item);
        }

        _blockMenu.Show(this, location);

        static string NameOf(Schedule s) => s.EmployeeName ?? $"ID:{s.EmployeeId}";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _blockMenu?.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>어두운 메뉴. 기본 강조색(밝은 하늘색)은 흰 글자가 안 읽혀 직접 칠한다.</summary>
    private sealed class DarkMenuRenderer() : ToolStripProfessionalRenderer(new DarkMenuColors())
    {
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            using var brush = new SolidBrush(e.Item.Selected ? ColorPalette.TextTertiary : ColorPalette.Card);
            e.Graphics.FillRectangle(brush, new Rectangle(Point.Empty, e.Item.Size));
        }
    }

    private sealed class DarkMenuColors : ProfessionalColorTable
    {
        public override Color MenuBorder => ColorPalette.Border;
        public override Color ToolStripDropDownBackground => ColorPalette.Card;
        public override Color SeparatorDark => ColorPalette.Border;
        public override Color SeparatorLight => ColorPalette.Border;
    }

    private (int dayIdx, int slotIdx) HitTest(Point pt)
    {
        var days = (int)(_weekEnd - _weekStart).TotalDays + 1;
        var cellW = (Width - TimeColWidth) / Math.Max(days, 1);
        var cellH = Math.Max(18, (Height - HeaderHeight) / TimeHelper.TimeSlots.Length);

        if (pt.X < TimeColWidth || pt.Y < HeaderHeight) return (-1, -1);

        var dayIdx = (pt.X - TimeColWidth) / cellW;
        var slotIdx = (pt.Y - HeaderHeight) / cellH;

        if (dayIdx >= days || slotIdx >= TimeHelper.TimeSlots.Length) return (-1, -1);
        return (dayIdx, slotIdx);
    }
}

public class ScheduleBlockClickEventArgs(Schedule schedule) : EventArgs
{
    public Schedule Schedule { get; } = schedule;
}

public class EmptyCellClickEventArgs(DateTime date, string timeSlot) : EventArgs
{
    public DateTime Date { get; } = date;
    public string TimeSlot { get; } = timeSlot;
}
