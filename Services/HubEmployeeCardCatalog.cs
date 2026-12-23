using Dapper;
using Microsoft.Data.SqlClient;
using Models.Repos.Models;
using MvvmHelpers;
using ViewModels.Repos.Hubs.IServices;

namespace Services;

/// <summary>Refresh outside the weighing hot path; never writes SQL or commands firmware.</summary>
public class HubEmployeeCardCatalog(IMainService mainService) : IHubEmployeeCardCatalog
{
    [Flags]
    public enum Changes { None = 0, Employees = 1, Cards = 2 }

    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(15);
    private const int QueryTimeoutSeconds = 10;
    private const string CatalogQuery = """
        SELECT * FROM dbo.NhanVienDaiThanh;
        SELECT t.*, nv.Name AS NhanVienName, nv.MaHoSo AS MaSo
        FROM dbo.TheTu AS t
        LEFT JOIN dbo.NhanVienDaiThanh AS nv ON nv.MaNhanVien = t.MaNhanVien;
        """;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private Dictionary<string, object>? _employeeValues, _cardValues;
    private ObservableRangeCollection<NhanVienDaiThanh>? _publishedEmployees;
    private ObservableRangeCollection<TheTu>? _publishedCards;

    public async Task RefreshAsync(CancellationToken cancellationToken = default) =>
        await RefreshCoreAsync(false, cancellationToken);

    public Task<Changes> RefreshChangedAsync(CancellationToken cancellationToken = default) =>
        RefreshCoreAsync(true, cancellationToken);

    public Task<Changes> RefreshSignaledAsync(Changes requested, CancellationToken cancellationToken = default) =>
        RefreshCoreAsync(true, cancellationToken, requested, waitForGate: true);

    private async Task<Changes> RefreshCoreAsync(bool changedOnly, CancellationToken cancellationToken,
        Changes requested = Changes.Employees | Changes.Cards, bool waitForGate = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RefreshTimeout);
        if (changedOnly && !waitForGate)
        {
            // Background work must not queue behind an operator refresh or overlap another read.
            if (!await _refreshGate.WaitAsync(0, timeout.Token)) return Changes.None;
        }
        else await _refreshGate.WaitAsync(timeout.Token);
        try
        {
            List<NhanVienDaiThanh>? employees = null;
            List<TheTu>? cards = null;
            switch (requested)
            {
                case Changes.Employees: employees = await ReadEmployeesAsync(timeout.Token); break;
                case Changes.Cards: cards = await ReadCardsAsync(timeout.Token); break;
                case Changes.Employees | Changes.Cards: (employees, cards) = await ReadAsync(timeout.Token); break;
                default: return Changes.None;
            }
            var employeeValues = employees?.ToDictionary(x => x.MaNhanVien, EmployeeValues, StringComparer.Ordinal);
            var cardValues = cards?.ToDictionary(x => x.MaTheTu, CardValues, StringComparer.Ordinal);
            var employeeVm = employees is null ? null : mainService.VmNhanVien;
            var cardVm = cards is null ? null : mainService.VmThe;
            var changeEmployees = employeeValues is not null && (!changedOnly || !ReferenceEquals(employeeVm!.Items, _publishedEmployees) || !Same(_employeeValues, employeeValues));
            var changeCards = cardValues is not null && (!changedOnly || !ReferenceEquals(cardVm!.Items, _publishedCards) || !Same(_cardValues, cardValues));
            var nextEmployees = changeEmployees ? new ObservableRangeCollection<NhanVienDaiThanh>(employees!) : null;
            var nextCards = changeCards ? new ObservableRangeCollection<TheTu>(cards!) : null;
            timeout.Token.ThrowIfCancellationRequested();
            // Publish replacements only once both reads and comparisons succeeded. Never clear live lists.
            var changes = Changes.None;
            if (nextEmployees is not null)
            {
                employeeVm!.Items = _publishedEmployees = nextEmployees;
                _employeeValues = employeeValues;
                changes |= Changes.Employees;
            }
            if (nextCards is not null)
            {
                cardVm!.Items = _publishedCards = nextCards;
                _cardValues = cardValues;
                changes |= Changes.Cards;
            }
            return changes;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    protected virtual Task<List<NhanVienDaiThanh>> ReadEmployeesAsync(CancellationToken token) =>
        ReadOneAsync<NhanVienDaiThanh>("SELECT * FROM dbo.NhanVienDaiThanh;", token);

    protected virtual Task<List<TheTu>> ReadCardsAsync(CancellationToken token) => ReadOneAsync<TheTu>("""
        SELECT t.*, nv.Name AS NhanVienName, nv.MaHoSo AS MaSo
        FROM dbo.TheTu AS t LEFT JOIN dbo.NhanVienDaiThanh AS nv ON nv.MaNhanVien = t.MaNhanVien;
        """, token);

    private async Task<List<T>> ReadOneAsync<T>(string sql, CancellationToken token)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(token);
        return (await connection.QueryAsync<T>(new CommandDefinition(sql, commandTimeout: QueryTimeoutSeconds,
            cancellationToken: token))).AsList();
    }

    private static bool Same(Dictionary<string, object>? previous, Dictionary<string, object> next) =>
        previous != null && previous.Count == next.Count &&
        next.All(row => previous.TryGetValue(row.Key, out var value) && Equals(value, row.Value));

    // Compare immutable field values, not object identity, row order or just modification dates.
    private static object EmployeeValues(NhanVienDaiThanh x) =>
        (x.MaChamCong, x.MaHoSo, x.Xuong, x.Name, x.BirthDate, x.DeptCode0, x.DeptName0, x.ChucVu,
         x.GenderName, x.Tel, x.Address, x.JobPositionName0, x.FirstWorkingDate, x.IsShowDinhMuc,
         x.IsContracting, x.IsPhucVu, x.IsHuman, x.IsGiaCong, x.AC, x.IsChucNang, x.LoaiSanLuong,
         x.IsBanKiem, x.IsNhanVienCat, x.IsNhom, x.MNgay);

    private static object CardValues(TheTu x) => (x.MaNhanVien, x.NgayGio, x.PCName, x.NhanVienName, x.MaSo);

    protected virtual async Task<(List<NhanVienDaiThanh> Employees, List<TheTu> Cards)> ReadAsync(CancellationToken cancellation)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellation);
        using var results = await connection.QueryMultipleAsync(new CommandDefinition(
            CatalogQuery, commandTimeout: QueryTimeoutSeconds, cancellationToken: cancellation));
        var employees = (await results.ReadAsync<NhanVienDaiThanh>()).ToList();
        var cards = (await results.ReadAsync<TheTu>()).ToList();
        return (employees, cards);
    }

    protected virtual SqlConnection CreateConnection() => new(AppViewModels.Base.Ins.ConnectionString);
}
