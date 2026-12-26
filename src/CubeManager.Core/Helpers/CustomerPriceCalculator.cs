namespace CubeManager.Core.Helpers;

/// <summary>인별 할인 (1인당 택1)</summary>
public enum CustomerDiscount { None, Military, Birthday, Revisit, Review }

/// <summary>손님 1명의 결제수단과 할인. 아동은 할인 없이 결제수단만 적용된다.</summary>
public sealed record CustomerEntry(
    bool IsChild,
    bool IsCashOrTransfer,
    CustomerDiscount Discount = CustomerDiscount.None,
    int RevisitThemes = 1,
    bool IsFifthVisit = false);

/// <summary>계산 결과. Amounts 는 입력 순서와 1:1 대응하는 손님별 금액.</summary>
public sealed record CustomerPriceResult(
    IReadOnlyList<int> Amounts, int CardTotal, int CashTotal, IReadOnlyList<string> Breakdown)
{
    public int Total => CardTotal + CashTotal;
}

/// <summary>
/// 손님 요금 계산. 성인 요금표 + 아동(초2이하) + 할인(계좌·현금/군인/생일/재방문/리뷰).
/// 결제수단은 손님마다 다를 수 있어 카드/계좌·현금 합계를 따로 낸다.
/// </summary>
public static class CustomerPriceCalculator
{
    // 성인 요금표 (인원 → 금액)
    private static readonly Dictionary<int, int> PriceTable = new()
    {
        [2] = 36_000, [3] = 51_000, [4] = 64_000,
        [5] = 75_000, [6] = 84_000, [7] = 91_000
    };

    public const int ChildCashPrice = 10_000;
    public const int ChildCardPrice = 11_000;
    public const int AccountDiscount = 1_000;   // 성인 1인당 (계좌·현금)
    private const int MilitaryDiscount = 2_000; // 인당
    private const int BirthdayDiscount = 2_000; // 인당
    private const int RevisitPerTheme = 1_000;  // 테마당
    private const int ReviewDiscount = 1_000;   // 인당
    private const int FifthVisitUnit = 1_000;   // 5번째 방문 50% 할인 후 1,000원 미만 절삭

    public static CustomerPriceResult Calculate(IReadOnlyList<CustomerEntry> customers)
    {
        var adults = customers.Count(c => !c.IsChild);
        if (!PriceTable.TryGetValue(adults, out var basePrice))
            basePrice = adults <= 1 ? 0 : PriceTable[PriceTable.Keys.Max()];

        var perPerson = adults > 0 ? basePrice / adults : 0;
        var remainder = basePrice - perPerson * adults; // 나누어떨어지지 않으면 첫 성인이 부담

        // 재방문 5번째: 1인분의 50%만 결제, 1,000원 미만 절삭
        var fifthVisitPay = perPerson / 2 / FifthVisitUnit * FifthVisitUnit;

        var amounts = new List<int>(customers.Count);
        foreach (var c in customers)
        {
            if (c.IsChild)
            {
                amounts.Add(c.IsCashOrTransfer ? ChildCashPrice : ChildCardPrice);
                continue;
            }

            var amount = perPerson + remainder - DiscountOf(c, perPerson, fifthVisitPay);
            remainder = 0;
            if (c.IsCashOrTransfer) amount -= AccountDiscount;
            amounts.Add(Math.Max(0, amount));
        }

        var cashTotal = customers.Zip(amounts).Where(x => x.First.IsCashOrTransfer).Sum(x => x.Second);
        return new CustomerPriceResult(amounts, amounts.Sum() - cashTotal, cashTotal,
            BuildBreakdown(customers, adults, basePrice, perPerson, fifthVisitPay));
    }

    private static int DiscountOf(CustomerEntry c, int perPerson, int fifthVisitPay) => c.Discount switch
    {
        CustomerDiscount.Military => MilitaryDiscount,
        CustomerDiscount.Birthday => BirthdayDiscount,
        CustomerDiscount.Revisit => c.IsFifthVisit ? perPerson - fifthVisitPay : c.RevisitThemes * RevisitPerTheme,
        CustomerDiscount.Review => ReviewDiscount,
        _ => 0
    };

    private static List<string> BuildBreakdown(IReadOnlyList<CustomerEntry> customers,
        int adults, int basePrice, int perPerson, int fifthVisitPay)
    {
        var lines = new List<string> { $"성인 기본가: {basePrice:N0}원 ({adults}인)" };

        void Add(string label, int count, int unit, char sign, string unitName = "명")
        {
            if (count > 0) lines.Add($"{label}: {sign}{count * unit:N0}원 ({count}{unitName} × {unit:N0})");
        }

        var adultList = customers.Where(c => !c.IsChild).ToList();
        int CountOf(CustomerDiscount d) => adultList.Count(c => c.Discount == d);

        Add("아동(카드)", customers.Count(c => c.IsChild && !c.IsCashOrTransfer), ChildCardPrice, '+');
        Add("아동(계좌·현금)", customers.Count(c => c.IsChild && c.IsCashOrTransfer), ChildCashPrice, '+');
        Add("계좌·현금 할인", adultList.Count(c => c.IsCashOrTransfer), AccountDiscount, '-');
        Add("군인 할인", CountOf(CustomerDiscount.Military), MilitaryDiscount, '-');
        Add("생일 할인", CountOf(CustomerDiscount.Birthday), BirthdayDiscount, '-');

        var revisits = adultList.Where(c => c.Discount == CustomerDiscount.Revisit).ToList();
        Add("재방문 할인", revisits.Where(c => !c.IsFifthVisit).Sum(c => c.RevisitThemes), RevisitPerTheme, '-', "테마");
        Add("재방문 5번째(50%)", revisits.Count(c => c.IsFifthVisit), perPerson - fifthVisitPay, '-');
        Add("리뷰 할인", CountOf(CustomerDiscount.Review), ReviewDiscount, '-');
        return lines;
    }
}
