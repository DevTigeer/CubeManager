using System.Drawing;
using CubeManager.Core.Helpers;
using CubeManager.Helpers;

namespace CubeManager.Dialogs;

/// <summary>
/// 손님 요금 계산기. 손님마다 결제수단(카드 / 계좌·현금)과 할인을 고르면
/// 1인 금액과 결제수단별 합계를 바로 보여 준다. 계산식은 CustomerPriceCalculator.
/// </summary>
public class CustomerCalcDialog : Form
{
    private const int ContentLeft = 15;
    private const int ContentWidth = 610;
    private const int RowHeight = 32;
    private const int VisibleRows = 7; // 성인 최대 인원까지 스크롤 없이 표시

    // 손님 행의 열 위치 (제목 줄과 공유)
    private const int PayX = 64, DiscountX = 234, AmountX = 502, AmountWidth = 84;

    private readonly NumericUpDown _numAdults;
    private readonly NumericUpDown _numChildren;
    private readonly FlowLayoutPanel _rowsPanel;
    private readonly Label _lblBreakdown;
    private readonly Label _lblCard;
    private readonly Label _lblCash;
    private readonly Label _lblTotal;

    private readonly List<CustomerRow> _adults = [];
    private readonly List<CustomerRow> _children = [];
    private readonly float _scale; // 윈도우 화면 배율(125% 등)에 맞춘 배치 확대
    private bool _updating; // 여러 행을 한 번에 바꿀 때 재계산을 1회로 묶음

    public CustomerCalcDialog()
    {
        Text = "금액계산";
        Tag = "__titleBarAdded"; // 제목 줄을 직접 그리므로 전역 스타일의 타이틀바 추가 생략
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("맑은 고딕", 10f, FontStyle.Bold);
        BackColor = ColorPalette.Surface;
        ForeColor = ColorPalette.Text;

        Controls.Add(BuildTitleBar());

        // ─── 인원 ───
        var y = 52;
        Controls.Add(MakeLabel("성인", ContentLeft, y, 40));
        _numAdults = MakeNumeric(ContentLeft + 42, y, 60, 2, 7, 2);
        _numAdults.ValueChanged += (_, _) => SyncRows();
        Controls.Add(_numAdults);

        Controls.Add(MakeLabel("아동(초2 이하)", 145, y, 110));
        _numChildren = MakeNumeric(257, y, 60, 0, 5, 0);
        _numChildren.ValueChanged += (_, _) => SyncRows();
        Controls.Add(_numChildren);

        // ─── 결제수단 일괄 적용 ───
        y += 40;
        Controls.Add(MakeLabel("결제수단 한 번에", ContentLeft, y, 125));
        Controls.Add(MakeBulkButton("전원 카드", 145, y, 100, cash: false));
        Controls.Add(MakeBulkButton("전원 계좌·현금", 251, y, 130, cash: true));
        Controls.Add(MakeCaption(
            $"계좌·현금은 1인당 {CustomerPriceCalculator.AccountDiscount:N0}원 할인",
            392, y + 5, ContentLeft + ContentWidth - 392));

        // ─── 손님별 결제수단 + 할인 ───
        y += 42;
        Controls.Add(MakeCaption("손님", ContentLeft, y, 60));
        Controls.Add(MakeCaption("결제수단", ContentLeft + PayX, y, 160));
        Controls.Add(MakeCaption("할인 (1인 1개)", ContentLeft + DiscountX, y, 160));
        Controls.Add(MakeCaption("낼 금액", ContentLeft + AmountX, y, AmountWidth, ContentAlignment.MiddleRight));

        y += 22;
        _rowsPanel = new FlowLayoutPanel
        {
            Location = new Point(ContentLeft, y),
            Size = new Size(ContentWidth, RowHeight * VisibleRows),
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true
        };
        Controls.Add(_rowsPanel);

        y += _rowsPanel.Height + 8;
        Controls.Add(new Panel
        {
            Location = new Point(ContentLeft, y), Size = new Size(ContentWidth, 1),
            BackColor = ColorPalette.Border
        });

        // ─── 계산 결과: 왼쪽 내역, 오른쪽 결제수단별 합계 ───
        y += 8;
        const int resultHeight = 164;
        _lblBreakdown = new Label
        {
            Location = new Point(ContentLeft, y), Size = new Size(355, resultHeight),
            Font = new Font("맑은 고딕", 9f, FontStyle.Bold),
            ForeColor = ColorPalette.TextSecondary
        };
        Controls.Add(_lblBreakdown);

        const int totalsX = 385, totalsWidth = ContentLeft + ContentWidth - totalsX;
        Controls.Add(MakeLabel("카드", totalsX, y, 90));
        _lblCard = MakeLabel("", totalsX + 90, y, totalsWidth - 90, ContentAlignment.MiddleRight);
        Controls.Add(MakeLabel("계좌·현금", totalsX, y + 28, 90));
        _lblCash = MakeLabel("", totalsX + 90, y + 28, totalsWidth - 90, ContentAlignment.MiddleRight);
        Controls.Add(new Panel
        {
            Location = new Point(totalsX, y + 62), Size = new Size(totalsWidth, 1),
            BackColor = ColorPalette.Border
        });
        Controls.Add(MakeLabel("합계", totalsX, y + 74, 60));
        _lblTotal = new Label
        {
            Location = new Point(totalsX + 60, y + 66), Size = new Size(totalsWidth - 60, 42),
            Font = new Font("맑은 고딕", 18f, FontStyle.Bold),
            ForeColor = Color.White,
            TextAlign = ContentAlignment.MiddleRight
        };
        Controls.AddRange([_lblCard, _lblCash, _lblTotal]);

        // ─── 버튼 ───
        var btnCopy = ButtonFactory.CreatePrimary("합계 복사", 110);
        btnCopy.Location = new Point(totalsX + 32, y + resultHeight - 36);
        btnCopy.Click += (_, _) =>
        {
            Clipboard.SetText(_lblTotal.Text.Replace(",", "").Replace("원", "").Trim());
            ToastNotification.Show("합계 금액이 복사되었습니다.", ToastType.Success);
        };
        var btnClose = ButtonFactory.CreateSecondary("닫기", 90);
        btnClose.Location = new Point(ContentLeft + ContentWidth - 90, y + resultHeight - 36);
        btnClose.Click += (_, _) => Close();
        Controls.AddRange([btnCopy, btnClose]);
        AcceptButton = btnCopy;
        CancelButton = btnClose;

        ClientSize = new Size(ContentLeft * 2 + ContentWidth, y + resultHeight + 14);

        // 글꼴은 배율을 따라 커지므로 칸도 같이 키운다. 화면보다 커지지는 않게 제한
        var maxHeight = Screen.PrimaryScreen?.WorkingArea.Height ?? ClientSize.Height;
        _scale = Math.Min(DeviceDpi / 96f, (float)maxHeight / ClientSize.Height);
        Scale(new SizeF(_scale, _scale));
        SyncRows();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(ColorPalette.Border);
        e.Graphics.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
    }

    /// <summary>인원 수에 맞게 행을 끝에서만 더하고 빼서, 이미 고른 값은 유지한다.</summary>
    private void SyncRows()
    {
        _rowsPanel.SuspendLayout();
        // 전원 계좌·현금으로 맞춰 둔 상태에서 인원을 늘리면 새 손님도 따라간다
        var newRowCash = _adults.Count > 0 && _adults.Concat(_children).All(r => r.IsCashOrTransfer);

        Resize(_adults, (int)_numAdults.Value, isChild: false);
        Resize(_children, (int)_numChildren.Value, isChild: true);

        var index = 0;
        foreach (var row in _adults.Concat(_children))
            _rowsPanel.Controls.SetChildIndex(row.Panel, index++);
        _rowsPanel.ResumeLayout();
        Recalculate();

        void Resize(List<CustomerRow> rows, int count, bool isChild)
        {
            while (rows.Count > count)
            {
                rows[^1].Panel.Dispose();
                rows.RemoveAt(rows.Count - 1);
            }
            while (rows.Count < count)
            {
                var row = new CustomerRow(rows.Count + 1, isChild, newRowCash, Recalculate);
                row.Panel.Scale(new SizeF(_scale, _scale));
                rows.Add(row);
                _rowsPanel.Controls.Add(row.Panel);
            }
        }
    }

    private void SetAllPayments(bool cash)
    {
        _updating = true;
        foreach (var row in _adults.Concat(_children))
            row.IsCashOrTransfer = cash;
        _updating = false;
        Recalculate();
    }

    /// <summary>실시간 요금 재계산</summary>
    private void Recalculate()
    {
        if (_updating) return;

        var rows = _adults.Concat(_children).ToList();
        var result = CustomerPriceCalculator.Calculate(rows.Select(r => r.ToEntry()).ToList());

        for (var i = 0; i < rows.Count; i++)
            rows[i].ShowAmount(result.Amounts[i]);

        _lblBreakdown.Text = string.Join("\n", result.Breakdown);
        SetSubtotal(_lblCard, result.CardTotal);
        SetSubtotal(_lblCash, result.CashTotal);
        _lblTotal.Text = $"{result.Total:N0}원";

        static void SetSubtotal(Label label, int amount)
        {
            label.Text = $"{amount:N0}원";
            label.ForeColor = amount > 0 ? Color.White : ColorPalette.TextTertiary;
        }
    }

    private Panel BuildTitleBar()
    {
        var bar = new Panel { Dock = DockStyle.Top, Height = 38, BackColor = ColorPalette.Card };
        var title = new Label
        {
            Text = Text, Dock = DockStyle.Fill, Padding = new Padding(14, 0, 0, 0),
            Font = DesignTokens.FontBodyLarge, ForeColor = ColorPalette.Text,
            TextAlign = ContentAlignment.MiddleLeft
        };

        // 뒤에 가려진 예약 목록을 볼 수 있도록 제목 줄을 끌어 이동
        var dragStart = Point.Empty;
        title.MouseDown += (_, e) => dragStart = e.Location;
        title.MouseMove += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                Location = new Point(Left + e.X - dragStart.X, Top + e.Y - dragStart.Y);
        };

        bar.Controls.Add(title);
        return bar;
    }

    private Button MakeBulkButton(string text, int x, int y, int width, bool cash)
    {
        var btn = ButtonFactory.CreateSecondary(text, width);
        btn.Location = new Point(x, y);
        btn.Height = 30;
        btn.Click += (_, _) => SetAllPayments(cash);
        return btn;
    }

    private static NumericUpDown MakeNumeric(int x, int y, int width, int min, int max, int value) => new()
    {
        Location = new Point(x, y), Size = new Size(width, 28),
        Minimum = min, Maximum = max, Value = value,
        BackColor = ColorPalette.Card, ForeColor = Color.White
    };

    private static Label MakeLabel(string text, int x, int y, int width,
        ContentAlignment align = ContentAlignment.MiddleLeft) => new()
    {
        Text = text, Location = new Point(x, y), Size = new Size(width, 28),
        ForeColor = ColorPalette.Text, TextAlign = align
    };

    private static Label MakeCaption(string text, int x, int y, int width,
        ContentAlignment align = ContentAlignment.MiddleLeft) => new()
    {
        Text = text, Location = new Point(x, y), Size = new Size(width, 20),
        Font = DesignTokens.FontCaption, ForeColor = ColorPalette.TextSecondary, TextAlign = align
    };

    /// <summary>손님 1명의 입력 행: [카드 | 계좌·현금] + 할인(성인만) + 낼 금액</summary>
    private sealed class CustomerRow
    {
        private readonly bool _isChild;
        private readonly RadioButton _rbCard;
        private readonly RadioButton _rbCash;
        private readonly ComboBox? _cmbDiscount;
        private readonly NumericUpDown? _numThemes;
        private readonly CheckBox? _chkFifth;
        private readonly Label _lblAmount;

        public Panel Panel { get; }

        public bool IsCashOrTransfer
        {
            get => _rbCash.Checked;
            set => (value ? _rbCash : _rbCard).Checked = true;
        }

        public CustomerRow(int number, bool isChild, bool cash, Action onChanged)
        {
            _isChild = isChild;
            Panel = new Panel
            {
                Size = new Size(ContentWidth - SystemInformation.VerticalScrollBarWidth - 2, RowHeight),
                Margin = Padding.Empty
            };

            // 라디오 버튼 2개를 붙인 양자택일 버튼 (Tab/방향키 동작은 라디오 기본 기능)
            _rbCard = MakeSegment("카드", PayX, 62, ColorPalette.AccentBlue);
            _rbCash = MakeSegment("계좌·현금", PayX + 61, 92, ColorPalette.AccentGreen);
            IsCashOrTransfer = cash;
            _rbCash.CheckedChanged += (_, _) => onChanged();

            _lblAmount = MakeLabel("", AmountX, 1, AmountWidth, ContentAlignment.MiddleRight);
            Panel.Controls.AddRange(
                [MakeLabel($"{(isChild ? "아동" : "손님")} {number}", 0, 1, 60), _rbCard, _rbCash, _lblAmount]);
            if (isChild) return;

            _cmbDiscount = new ComboBox
            {
                Location = new Point(DiscountX, 2), Size = new Size(84, 26),
                DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
                Items = { "없음", "군인", "생일", "재방문", "리뷰" }, // CustomerDiscount 순서와 동일
                Font = new Font("맑은 고딕", 9.5f, FontStyle.Bold),
                BackColor = ColorPalette.Card, ForeColor = Color.White
            };
            _cmbDiscount.SelectedIndex = 0;

            _numThemes = MakeNumeric(DiscountX + 90, 2, 44, 1, 10, 1);
            var lblThemes = MakeLabel("테마", DiscountX + 135, 1, 38);
            _chkFifth = new CheckBox
            {
                Text = "5번째 50%", Location = new Point(DiscountX + 176, 1), Size = new Size(94, 28),
                Font = DesignTokens.FontCaption, ForeColor = ColorPalette.Text
            };
            _numThemes.Visible = lblThemes.Visible = _chkFifth.Visible = false;

            _cmbDiscount.SelectedIndexChanged += (_, _) =>
            {
                var isRevisit = _cmbDiscount.SelectedIndex == (int)CustomerDiscount.Revisit;
                _numThemes.Visible = lblThemes.Visible = _chkFifth.Visible = isRevisit;
                if (!isRevisit) _chkFifth.Checked = false;
                onChanged();
            };
            _numThemes.ValueChanged += (_, _) => onChanged();
            _chkFifth.CheckedChanged += (_, _) =>
            {
                _numThemes.Enabled = !_chkFifth.Checked; // 5번째는 테마당 할인 대신 50% 적용
                onChanged();
            };

            Panel.Controls.AddRange([_cmbDiscount, _numThemes, lblThemes, _chkFifth]);
        }

        public CustomerEntry ToEntry() => new(
            _isChild, IsCashOrTransfer,
            (CustomerDiscount)(_cmbDiscount?.SelectedIndex ?? 0),
            (int)(_numThemes?.Value ?? 1),
            _chkFifth?.Checked ?? false);

        public void ShowAmount(int amount) => _lblAmount.Text = $"{amount:N0}원";

        private static RadioButton MakeSegment(string text, int x, int width, (Color Light, Color Main) accent)
        {
            var rb = new RadioButton
            {
                Text = text, Location = new Point(x, 2), Size = new Size(width, 27),
                Appearance = Appearance.Button, FlatStyle = FlatStyle.Flat,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("맑은 고딕", 9.5f, FontStyle.Bold),
                BackColor = ColorPalette.Surface, Cursor = Cursors.Hand
            };
            rb.FlatAppearance.CheckedBackColor = accent.Light;
            ApplyState();
            rb.CheckedChanged += (_, _) => ApplyState();
            rb.Enter += (_, _) => rb.FlatAppearance.BorderSize = 2; // 키보드 포커스 표시
            rb.Leave += (_, _) => rb.FlatAppearance.BorderSize = 1;
            return rb;

            void ApplyState()
            {
                rb.ForeColor = rb.Checked ? Color.White : ColorPalette.TextSecondary;
                rb.FlatAppearance.BorderColor = rb.Checked ? accent.Main : ColorPalette.Border;
                rb.FlatAppearance.MouseOverBackColor = rb.Checked ? accent.Light : ColorPalette.Card;
                if (rb.Checked) rb.BringToFront(); // 맞닿은 테두리는 선택된 쪽 색으로 보이게
            }
        }
    }
}
