using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Threading;
using AppViewModels;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Models.Repos.Models;
using Newtonsoft.Json;
using ToolsEx;
using Vars;
using Vars.Hubs;
using ViewModels.Repos.Hubs.IServices;
using ObservableObject = CommunityToolkit.Mvvm.ComponentModel.ObservableObject;
using System.Net.Http;
using System.Net.Http.Headers;

namespace Services;

public partial class MayCansService : ObservableObject, IMayCansService, IHqFirmwareIdentitySender
{
    private const int MaxSize = 150;
    private const int MinSize = 100;
    private readonly IHostApplicationLifetime _appLifetime;
    private readonly HighThroughputQueue<PhieuCanBTPDinhHinh> _btpDinhHinhQueue;
    private readonly int _notifyIntervalMilliseconds = 100;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, MayCan> _pendingUpdates = new();
    private System.Threading.Timer? _notifyFlushTimer;
    private readonly object _notifyTimerLock = new();
    private bool _notifyFlushRunning;
    private long _notifyGeneration;
    private readonly HighThroughputQueue<PhieuCanTPDinhHinh> _tpDinhHinhQueue;
    private readonly IHubContext<ChatHub> hubContext;
    private readonly IMainService vmMain;
    // private CancellationTokenSource _debounceCancellationTokenSource;
    private readonly HttpClient Http;

    [ObservableProperty] private ConcurrentDictionary<string, MayCan> items = new();

    [ObservableProperty] private List<MayCan> selectedItems = new();

    public MayCansService(IMainService vmMain, IHubContext<ChatHub> hubContext,
        HighThroughputQueue<PhieuCanBTPDinhHinh> btpDinhHinhQueue,
        HighThroughputQueue<PhieuCanTPDinhHinh> tpDinhHinhQueue, IHostApplicationLifetime appLifetime, IHttpClientFactory httpClientFactory)
    {
        _appLifetime = appLifetime;
        this.vmMain = vmMain;
        this.hubContext = hubContext;
        _btpDinhHinhQueue = btpDinhHinhQueue;
        Http = httpClientFactory.CreateClient();
        _tpDinhHinhQueue = tpDinhHinhQueue;
        try
        {
            Load();
            // Task.Run(() => StartCleanQueue(_appLifetime.ApplicationStopping));
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            // Console.WriteLine(e);
            //throw;
            VmMessage.SetExceptionCommand.Execute(e);
        }
    }



    private AppViewModel VmApp => AppViewModel.Instance;
    private MessageViewModel VmMessage => MessageViewModel.Instance;

    #region IMayCansService Members

    public MayCan? Find(string id)
    {
        try
        {
            Items.TryGetValue(id, out var mayCan);
            return mayCan;
            //return Items.FirstOrDefault(x => x.Id == id);
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            // throw;
            return null;
        }
    }

    public MayCan? Find(string id, bool isConnected)
    {
        var mayCan = Find(id);
        if (mayCan == null) return null;
        return mayCan.IsConnected ? mayCan : null;
    }

    public void AddItem(MayCan mayCan, object item)
    {
        if (mayCan.WKv == AppKV.Hq)
        {
            // Publish an immutable collection snapshot. Do not invoke grid/CollectionChanged
            // subscribers while changing rows on a firmware request's execution path.
            lock (mayCan)
            {
                var rows = mayCan.Items.Where(x => item is not HQ_PhieuCan incoming ||
                    x is not HQ_PhieuCan existing || existing.Id != incoming.Id).Take(99).ToList();
                rows.Insert(0, item);
                mayCan.Items = new MvvmHelpers.ObservableRangeCollection<object>(rows);
            }
            NotifyItemChanged(mayCan);
            return;
        }
        if (mayCan.Items.Count > 100) mayCan.Items.Remove(mayCan.Items.Last());

        mayCan.Items.Insert(0, item);
        ItemUpdated?.Invoke(mayCan);
    }

    public void AddorUpdate(MayCan? mayCan)
    {
        try
        {
            if (mayCan == null) return;
            Items.AddOrUpdate(mayCan.Id, item =>
            {
                ItemAdded?.Invoke(mayCan);
                return mayCan;
            }, (id, oldMayCan) =>
            {
                oldMayCan.CopyFrom(mayCan);
                ItemUpdated?.Invoke(mayCan);
                return oldMayCan;
            });
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            throw;
        }
    }

    public void Remove(string id)
    {
        try
        {
            // var item = Items.FirstOrDefault(x => x.Id == id);
            // if (item != null) Items.Replace(item);
            if (Items.TryRemove(id, out _)) ItemRemoved?.Invoke(id);
            //Console.WriteLine($"Item with id {id} not found.");
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            throw;
        }
    }

    public void Dis(string id)
    {
        try
        {
            var item = Find(id);
            if (item != null)
            {
                item.IsActive = false;
                //if (item.AType != AppType._type5)
                item.IsConnected = false;
                item.ConnectionId = "";
                ItemUpdated?.Invoke(item);
            }
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            throw;
        }
    }

    public void DisConnectionId(string id)
    {
        try
        {
            var item = Items.Values.FirstOrDefault(x => x.ConnectionId == id);
            if (item != null)
            {
                item.IsActive = false;
                //if (item.AType != AppType._type5)
                item.IsConnected = false;
                item.ConnectionId = "";
                ItemUpdated?.Invoke(item);
                // Update(item);
            }
            //OnItemChanged();
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            throw;
        }
    }

    public async Task ExpandHandler(MayCan mayCan)
    {
        mayCan.IsExpand = !mayCan.IsExpand;
        ItemUpdated?.Invoke(mayCan);
    }

    public void SetAllExpand(bool isExpanded)
    {
        foreach (var mayCan in Items.Values.ToList())
        {
            mayCan.IsExpand = isExpanded;
            ItemUpdated?.Invoke(mayCan);
        }
    }

    public void SetIsConnected(bool isConnected, string id)
    {
        // for (var i = 0; i < Items.Count; i++)
        // {
        //     var item = Items[i];
        //     //if (item.Id == id && item.AType != AppType._type5) item.IsConnected = isConnected;
        //     if (item.Id == id) item.IsConnected = isConnected;
        // }
        var mayCan = Find(id);
        if (mayCan != null)
        {
            mayCan.IsConnected = isConnected;
            ItemUpdated?.Invoke(mayCan);
            //if (mayCan.AType != AppType._type5)
            //    mayCan.IsConnected = isConnected;
            //else
            //    mayCan.IsConnected = true;
        }
        // OnItemChanged();
    }

    // public void Update(MayCan mayCan)
    // {
    //     // for (var i = 0; i < Items.Count; i++)
    //     // {
    //     //     var item = Items[i];
    //     //     if (item.Id == mayCan.Id)
    //     //     {
    //     //         item.MType = mayCan.MType;
    //     //         item.ConnectionId = mayCan.ConnectionId;
    //     //         item.DateTimeConnected = mayCan.DateTimeConnected;
    //     //         item.IPAddr = mayCan.IPAddr;
    //     //         item.IsActive = mayCan.IsActive;
    //     //         //if (item.AType != AppType._type5)
    //     //         item.IsConnected = mayCan.IsConnected;
    //     //         //else
    //     //         //    item.IsConnected = true;
    //     //         item.WKv = mayCan.WKv;
    //     //         item.AType = mayCan.AType;
    //     //     }
    //     // }
    //
    //     OnItemChanged();
    // }

    // public event EventHandler? ItemChanged;
    public event Action<MayCan>? ItemAdded;
    public event Action<MayCan>? ItemUpdated;
    public event Action<string>? ItemRemoved;

    public void NotifyItemChanged(MayCan mayCan)
    {
        try
        {
            // Coalesce: keep only the latest update per MayCan within the refresh window.
            _pendingUpdates[mayCan.Id] = mayCan;
            ScheduleNotifyFlush();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Queue notify failed: {ex.Message}");
        }
    }

    private void ScheduleNotifyFlush()
    {
        var due = _notifyIntervalMilliseconds > 0 ? _notifyIntervalMilliseconds : 50;
        lock (_notifyTimerLock)
        {
            // A slow browser subscriber must not create overlapping timer callbacks.
            if (_notifyFlushRunning) return;
            // Fixed refresh window: continuous traffic must not postpone rendering forever.
            if (_notifyFlushTimer != null) return;
            var generation = ++_notifyGeneration;
            _notifyFlushTimer = new System.Threading.Timer(_ => FlushPendingNotify(generation), null, due, Timeout.Infinite);
        }
    }

    private void FlushPendingNotify(long generation)
    {
        lock (_notifyTimerLock)
        {
            if (_notifyFlushRunning || generation != _notifyGeneration) return;
            _notifyFlushRunning = true;
            ++_notifyGeneration; // invalidate an already-queued stale callback
            _notifyFlushTimer?.Dispose();
            _notifyFlushTimer = null;
        }
        try
        {
            foreach (var key in _pendingUpdates.Keys.ToArray())
            {
                // Unlike ToArray()+Clear(), never erase a newer notification arriving mid-flush.
                if (!_pendingUpdates.TryRemove(key, out var value)) continue;
                try { ItemUpdated?.Invoke(value); }
                catch (Exception ex) { HqFirmwareSend.Log($"[UI NOTIFY ERROR] Error={ex.GetType().Name}"); }
            }
        }
        finally
        {
            lock (_notifyTimerLock)
            {
                _notifyFlushRunning = false;
                if (!_pendingUpdates.IsEmpty) ScheduleNotifyFlush();
            }
        }
    }

    public void NotifyItemsChanged(IEnumerable<MayCan> mayCans)
    {
        try
        {
            foreach (var mc in mayCans)
            {
                _pendingUpdates[mc.Id] = mc;
            }
            ScheduleNotifyFlush();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Queue bulk notify failed: {ex.Message}");
        }
    }
    public async Task<bool> CommandDoiKhuVuc(string id, AppKV khuVuc)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                var _appKV = "HQ";
                var amode = "1D0";
                switch (khuVuc)
                {
                    case AppKV.Main:
                        {

                            break;
                        }
                    case AppKV.DauAo:
                        break;
                    case AppKV.NguyenLieu:
                        {
                            _appKV = "NL";
                            amode = "1DM";
                            break;
                        }
                    case AppKV.BTPFillet:
                        {
                            _appKV = "BTP";
                            amode = "1D0";
                            break;
                        }
                    case AppKV.TPFillet:
                        {
                            _appKV = "TP";
                            amode = "1D0";
                            break;
                        }
                    case AppKV.BTPFilletv2:
                        {
                            _appKV = "BTP";
                            amode = "1D0";
                            break;
                        }
                    case AppKV.TPFilletv2:
                        {
                            _appKV = "TP";
                            amode = "1D0";
                            break;
                        }
                    case AppKV.PhuPham:
                        break;
                    case AppKV.BTPDinhHinh:
                        {
                            _appKV = "BTP";
                            amode = "1D0";
                            break;
                        }
                    case AppKV.TPDinhHinh:
                        {
                            _appKV = "TP";
                            amode = "1D0";
                            break;
                        }
                    case AppKV.XepKhuon:
                        {
                            _appKV = "XK";
                            amode = "1DM";
                            break;
                        }
                    case AppKV.BaoTu:
                        break;
                    case AppKV.CaoThit:
                        break;
                    case AppKV.XepKhuonRaCoi:
                        {
                            _appKV = "XK";
                            amode = "1DM";
                            break;
                        }
                    case AppKV.XepKhuonPhu:
                        {
                            _appKV = "XKPHU";
                            amode = "1D0";
                            break;
                        }
                    case AppKV.XepKhuonKXL:
                        break;
                    case AppKV.PhuPhamv2:
                        break;
                    case AppKV.Hq:
                        {
                            _appKV = "HQ";
                            amode = "1D0";
                            break;
                        }
                    case AppKV.XepKhuonBlock:
                        {
                            _appKV = "XKBLOCK";
                            amode = "1D0";
                            break;
                        }
                    default:
                        throw new ArgumentOutOfRangeException(nameof(khuVuc), khuVuc, null);
                }
                var settingsUri = DeviceSettingsAddress.Parse(item.IPAddr);
                var data = new
                {

                    Path = "appkv",
                    akv = _appKV,
                    amode = amode,
                    KVName = khuVuc.ToString()
                };
                using var requestMessage = new HttpRequestMessage(HttpMethod.Post, settingsUri)
                {
                    Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(data), Encoding.UTF8, "application/json")
                };

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var response = await Http.SendAsync(requestMessage, timeout.Token);

                if (!response.IsSuccessStatusCode)
                {
                    throw new Exception(response.ReasonPhrase);
                }



            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }
    public async Task<bool> CommandZero(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                item.TrongLuongTare = 0;
                //if (item.AType != AppType._type5)
                //{
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("ZERO", "0");
                //}
                //else
                //{
                //    var url = $"http://{item.IPAddr}/api/w/posts";
                //    var data = new { CMD = "ZERO",Path="zero"};
                //    var dataJson = JsonConvert.SerializeObject(data);
                //    var dJson1 = HttpPost($"{url}",dataJson);
                //}
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetNapThe(string id, bool isNapThe)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                item.IsNapThe = true;
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandTare(string id, decimal? trongLuongTare)
    {
        var connectionId = Find(id)?.ConnectionId;
        if (string.IsNullOrWhiteSpace(connectionId)) return false;
        var argument = (trongLuongTare ?? 0m).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await hubContext.Clients.Client(connectionId).SendAsync("TARE", argument);
        return true; // Sent to SignalR; this firmware does not ACK the tare result.
    }

    public async Task<bool> CommandGetLo(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                //if (item.AType != AppType._type5)
                //{
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("GETLO", "");
                //}
                //else
                //{
                //    var url = $"http://{item.IPAddr}/api/lo/gets?Path=getselecteditem";
                //    var dataJson = HttpGet(url);
                //    var json = JObject.Parse(dataJson);
                //    var datacount = 0;
                //    int.TryParse(json["datacount"]?.ToString(), out datacount);
                //    if (datacount > 0)
                //    {

                //        var maLo = (json.SelectToken("data[0].Id"))?.ToString();
                //        item.MaLo = maLo ?? string.Empty;
                //    }
                //}
            }
            catch (Exception e)
            {
                vmMain.VmMessage.MessageBoxShow(e.ToString(), "", 0);
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }


    private async Task SendHqSelectionCommandAsync(MayCan item, string target, string field, params object?[] arguments)
    {
        var connection = item.ConnectionId ?? "";
        var diagnostic = ScaleTraceJournal.Shared.Targets(item.Id)
            ? ScaleTraceJournal.Shared.Receive(item.MaXuong, item.Id, "SignalR /chathub", connection,
                stage: "HUB_TX_START", target: target,
                detail: arguments[0] is string { Length: <= 150 } value ? $"{field}={value}" : field)
            : null;
        try
        {
            await hubContext.Clients.Client(connection).SendCoreAsync(target, arguments);
            diagnostic?.Mark("HUB_TX_DONE", target: target);
        }
        catch (Exception ex)
        {
            diagnostic?.Mark("HUB_TX_ERROR", ex.GetType().Name, target: target);
            throw;
        }
    }

    public async Task<bool> CommandSetLo(string id, string maLo)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            if (item.WKv == AppKV.Hq)
            {
                await HqScaleSelection.SendChangeAsync(item, nameof(MayCan.MaLo), maLo,
                    () => SendHqSelectionCommandAsync(item, "SETLO", nameof(MayCan.MaLo), maLo));
                return true;
            }
            try
            {
                //if (item.AType != AppType._type5)
                //{
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SETLO", $"{maLo}");
                //    }
                //    else
                //    {
                //        var dataInsert = new { Id = maLo,NgayNguyenLieu = DateTime.Now.ToString("yyyyMMddhhmmss"),SuDung=true,MNgay = DateTime.Now.ToString("yyyyMMdd"),Path="insert"};
                //        var dataSelecteditem = new { Id = maLo,NgayNguyenLieu = DateTime.Now.ToString("yyyyMMddhhmmss"),SuDung=true,MNgay = DateTime.Now.ToString("yyyyMMdd"),Path="selecteditem"};
                //        if (item.WKv == AppKV.Hq)
                //        {
                //            var lo = vmMain.VmLo.GetHqLo(maLo);
                //            if (lo != null)
                //            {
                //                dataInsert = new
                //                {
                //                    Id = maLo, NgayNguyenLieu = $"{lo.NgayNguyenLieu.ToString("yyyyMMdd")}000000",
                //                    SuDung = lo.SuDung, MNgay = lo.MNgay.ToString("yyyyMMdd"), Path = "insert"
                //                };
                //                dataSelecteditem = new
                //                {
                //                    Id = maLo, NgayNguyenLieu = $"{lo.NgayNguyenLieu.ToString("yyyyMMdd")}000000",
                //                    SuDung = lo.SuDung, MNgay = lo.MNgay.ToString("yyyyMMdd"), Path = "selecteditem"
                //                };
                //            }
                //            else
                //            {
                //               var rlIn =  vmMain.VmLoHq.Insert(new HQ_Lo()
                //                {
                //                    Id = maLo, NgayNguyenLieu = DateOnly.FromDateTime(DateTime.Now), MNgay = DateTime.Now,
                //                    SuDung = true
                //                });
                //                if (rlIn >0)
                //                {
                //                    vmMain.VmLoHq.Items.Insert(0,maLo);
                //                    vmMain.VmLo.Items.Insert(0,maLo);
                //                }
                //            }
                //        }

                //        var url = $"http://{item.IPAddr}/api/lo/posts";

                //        var dataJsonInsert = JsonConvert.SerializeObject(dataInsert);
                //        var dataJsonSelecteditem = JsonConvert.SerializeObject(dataSelecteditem);
                //        var dJson1 = HttpPost($"{url}",dataJsonInsert);
                //        var dJson2 = HttpPost($"{url}", dataJsonSelecteditem);

                //        //var json = JObject.Parse(dataJson);
                //        //var datacount = 0;
                //        //int.TryParse(json["datacount"]?.ToString(), out datacount);
                //        //if (datacount > 0)
                //        //{

                //        //    //var maLo = (json.SelectToken("data[0].Id"))?.ToString();
                //        item.MaLo = maLo;
                //        //}
                //    }
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetPhuongTien(string id, string phuongTienId, string phuongTienName)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETPHUONGTIEN", $"{phuongTienId}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETPHUONGTIEN", $"{phuongTienId}", $"{phuongTienName}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetKhachHang(string id, string khachHangId, string khachHangName)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETKHACHHANG", $"{khachHangId}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETKHACHHANG", $"{khachHangId}", $"{khachHangName}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetNet(string id, string netId, string netName)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETNET", $"{netId}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETNET", $"{netId}", $"{netName}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetMau(string id, string mauId, string mauName)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETMAU", $"{mauId}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETMAU", $"{mauId}", $"{mauName}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetCongViec(string id, string congViecId, string congViecName)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETCONGVIEC", $"{congViecId}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETCONGVIEC", $"{congViecId}", $"{congViecName}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }


    public async Task<bool> CommandSetInfoCoi(string id, string dataCoiJson)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SETINFOCOI", dataCoiJson);
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                return false;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandGetThanhPham(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                //if (item.AType != AppType._type5)
                //{
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("GETTHANHPHAM", "");
                //}
                //else
                //{
                //    var url = $"http://{item.IPAddr}/api/thanhpham/gets?Path=getselecteditem";
                //    var dataJson = HttpGet(url);
                //    var json = JObject.Parse(dataJson);
                //    var datacount = 0;
                //    int.TryParse(json["datacount"]?.ToString(), out datacount);
                //    if (datacount > 0)
                //    {

                //        var maThanhPham = (json.SelectToken("data[0].Id"))?.ToString();
                //        item.MaThanhPham = maThanhPham ?? string.Empty;
                //    }
                //}
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandGetChieuXa(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("GETCHIEUXA", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandGetCoi(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("GETCOI", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetCoi(string id, string coiId, string coiName)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SETCOI", $"{coiId}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETCOI", $"{coiId}", $"{coiName}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandGetAo(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("GETAO", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetAo(string id, string aoId, string aoName)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SETAO", $"{aoId}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETAO", $"{aoId}", $"{aoName}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandGetPhuongTien(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("GETPHUONGTIEN", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandGetChatLuong(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("GETCHATLUONG", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetThanhPham(string id, string thanhPhamId, string thanhPhamName)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            if (item.WKv == AppKV.Hq)
            {
                await HqScaleSelection.SendChangeAsync(item, nameof(MayCan.MaThanhPham), thanhPhamId, async () =>
                {
                    if (item.MType == "DESKTOP")
                        await SendHqSelectionCommandAsync(item, "SETTHANHPHAM", nameof(MayCan.MaThanhPham), thanhPhamId);
                    else if (item.MType == "BOARD")
                        await SendHqSelectionCommandAsync(item, "SETTHANHPHAM", nameof(MayCan.MaThanhPham), thanhPhamId, thanhPhamName);
                    else throw new InvalidOperationException("Loại cân chưa hỗ trợ Set thành phẩm.");
                });
                return true;
            }
            try
            {
                //if (item.AType != AppType._type5)
                //{
                if (item.WKv == AppKV.XepKhuonRaCoi)
                {
                    try
                    {
                        var thanhPham = vmMain.VmThanhPhamChinhXepKhuon.Items.FirstOrDefault(x => x.Ma == thanhPhamId);
                        if (thanhPham != null)
                        {
                            item.ThamSoTangTrong = thanhPham.ThamSoTangTrong;
                            NotifyItemChanged(item);
                        }
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine(e);
                        // throw;
                    }

                }
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETTHANHPHAM", $"{thanhPhamId}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETTHANHPHAM", $"{thanhPhamId}", $"{thanhPhamName}");

                //}
                //else
                //{

                //    var url = $"http://{item.IPAddr}/api/thanhpham/posts";
                //    var dataIsnert = new { Id = thanhPhamId,Ten = thanhPhamName,SuDung=true,MNgay = DateTime.Now.ToString("yyyyMMdd"),Path="insert"};
                //    var dataSelecteditem = new { Id = thanhPhamId,Ten = thanhPhamName,SuDung=true,MNgay = DateTime.Now.ToString("yyyyMMdd"),Path="selecteditem"};
                //    var dataJsonInsert = JsonConvert.SerializeObject(dataIsnert);
                //    var dataJsonSelecteditem = JsonConvert.SerializeObject(dataSelecteditem);
                //    var dJson1 = HttpPost($"{url}",dataJsonInsert);
                //    var dJson2 = HttpPost($"{url}", dataJsonSelecteditem);
                //    item.MaThanhPham = thanhPhamId;
                //    //}
                //}
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandGetNguyenLieu(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                //if (item.AType != AppType._type5)
                //{
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("GETLOAINGUYENLIEU", "");
                //}
                //else
                //{
                //    var url = $"http://{item.IPAddr}/api/loainguyenlieu/gets?Path=getselecteditem";
                //    var dataJson = HttpGet(url);
                //    var json = JObject.Parse(dataJson);
                //    var datacount = 0;
                //    int.TryParse(json["datacount"]?.ToString(), out datacount);
                //    if (datacount > 0)
                //    {

                //        var maNguyenLieu = (json.SelectToken("data[0].Id"))?.ToString();
                //        item.MaLoaiNguyenLieu = maNguyenLieu ?? string.Empty;
                //    }
                //}
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetNguyenLieu(string id, string nguyenLieuId, string nguyenLieuName)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            if (item.WKv == AppKV.Hq)
            {
                await HqScaleSelection.SendChangeAsync(item, nameof(MayCan.MaLoaiNguyenLieu), nguyenLieuId, async () =>
                {
                    if (item.MType == "DESKTOP")
                        await SendHqSelectionCommandAsync(item, "SETLOAINGUYENLIEU", nameof(MayCan.MaLoaiNguyenLieu), nguyenLieuId);
                    else if (item.MType == "BOARD")
                        await SendHqSelectionCommandAsync(item, "SETLOAINGUYENLIEU", nameof(MayCan.MaLoaiNguyenLieu), nguyenLieuId, nguyenLieuName);
                    else throw new InvalidOperationException("Loại cân chưa hỗ trợ Set nguyên liệu.");
                });
                return true;
            }
            try
            {
                //if (item.AType != AppType._type5)
                //{
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETLOAINGUYENLIEU", $"{nguyenLieuId}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETLOAINGUYENLIEU", $"{nguyenLieuId}", $"{nguyenLieuName}");
                //}
                //else
                //{

                //    var url = $"http://{item.IPAddr}/api/loainguyenlieu/posts";
                //    var dataInsert = new { Id = nguyenLieuId,Ten = nguyenLieuName,SuDung=true,MNgay = DateTime.Now.ToString("yyyyMMdd"),Path="insert"};
                //    var dataSelectedItem = new { Id = nguyenLieuId,Ten = nguyenLieuName,SuDung=true,MNgay = DateTime.Now.ToString("yyyyMMdd"),Path="selecteditem"};
                //    var dataJsonInsert = JsonConvert.SerializeObject(dataInsert);
                //    var dataJsonSelectedItem = JsonConvert.SerializeObject(dataSelectedItem);
                //    var dJson1 = HttpPost($"{url}",dataJsonInsert);
                //    var dJson2 = HttpPost($"{url}", dataJsonSelectedItem);
                //    item.MaLoaiNguyenLieu = nguyenLieuId;
                //    //}
                //}
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                throw e;
                //return false;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandGetSize(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                //if (item.AType != AppType._type5)
                //{
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("GETSIZE", "");
                //}
                //else
                //{
                //    var url = $"http://{item.IPAddr}/api/size/gets?Path=getselecteditem";
                //    var dataJson = HttpGet(url);
                //    var json = JObject.Parse(dataJson);
                //    var datacount = 0;
                //    int.TryParse(json["datacount"]?.ToString(), out datacount);
                //    if (datacount > 0)
                //    {

                //        var masize = (json.SelectToken("data[0].Id"))?.ToString();
                //        item.MaSize = masize ?? string.Empty;
                //    }
                //}
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetSize(string id, string sizeId, string sizeName)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            if (item.WKv == AppKV.Hq)
            {
                await HqScaleSelection.SendChangeAsync(item, nameof(MayCan.MaSize), sizeId, async () =>
                {
                    if (item.MType == "DESKTOP")
                        await SendHqSelectionCommandAsync(item, "SETSIZE", nameof(MayCan.MaSize), sizeId);
                    else if (item.MType == "BOARD")
                        await SendHqSelectionCommandAsync(item, "SETSIZE", nameof(MayCan.MaSize), sizeId, sizeName);
                    else throw new InvalidOperationException("Loại cân chưa hỗ trợ Set size.");
                });
                return true;
            }
            try
            {
                //if (item.AType != AppType._type5)
                //{
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SETSIZE", $"{sizeId}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETSIZE", $"{sizeId}", $"{sizeName}");
                //}
                //else
                //{

                //    var url = $"http://{item.IPAddr}/api/size/posts";
                //    var dataInsert = new { Id = sizeId,Ten = sizeName,SuDung=true,MNgay = DateTime.Now.ToString("yyyyMMdd"),Path="insert"};
                //    var dataSelectedItem = new { Id = sizeId,Ten = sizeName,SuDung=true,MNgay = DateTime.Now.ToString("yyyyMMdd"),Path="selecteditem"};
                //    var dataJsonInsert = JsonConvert.SerializeObject(dataInsert);
                //    var dataJsonSelecteditem = JsonConvert.SerializeObject(dataSelectedItem);
                //    var dJson1 = HttpPost($"{url}",dataJsonInsert);
                //    var dJson2 = HttpPost($"{url}", dataJsonSelecteditem);
                //    item.MaSize = sizeId;
                //    //}
                //}
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }
    public async Task<bool> CommandSetChiSanLuong(string id, bool isChiSanLuong)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                //if (item.AType != AppType._type5)
                //{
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SendAsync", $"{isChiSanLuong}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETCHISANLUONG", $"{isChiSanLuong}");
                //}
                //else
                //{

                //    var url = $"http://{item.IPAddr}/api/size/posts";
                //    var dataInsert = new { Id = sizeId,Ten = sizeName,SuDung=true,MNgay = DateTime.Now.ToString("yyyyMMdd"),Path="insert"};
                //    var dataSelectedItem = new { Id = sizeId,Ten = sizeName,SuDung=true,MNgay = DateTime.Now.ToString("yyyyMMdd"),Path="selecteditem"};
                //    var dataJsonInsert = JsonConvert.SerializeObject(dataInsert);
                //    var dataJsonSelecteditem = JsonConvert.SerializeObject(dataSelectedItem);
                //    var dJson1 = HttpPost($"{url}",dataJsonInsert);
                //    var dJson2 = HttpPost($"{url}", dataJsonSelecteditem);
                //    item.MaSize = sizeId;
                //    //}
                //}
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }
    public async Task<bool> CommandGetChiSanLuong(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                var isChiSanLuong = item.IsChiSangLuong;
                //if (item.AType != AppType._type5)
                //{
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SendAsync", $"{isChiSanLuong}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETCHISANLUONG", $"{isChiSanLuong}");
                //}
                //else
                //{

                //    var url = $"http://{item.IPAddr}/api/size/posts";
                //    var dataInsert = new { Id = sizeId,Ten = sizeName,SuDung=true,MNgay = DateTime.Now.ToString("yyyyMMdd"),Path="insert"};
                //    var dataSelectedItem = new { Id = sizeId,Ten = sizeName,SuDung=true,MNgay = DateTime.Now.ToString("yyyyMMdd"),Path="selecteditem"};
                //    var dataJsonInsert = JsonConvert.SerializeObject(dataInsert);
                //    var dataJsonSelecteditem = JsonConvert.SerializeObject(dataSelectedItem);
                //    var dJson1 = HttpPost($"{url}",dataJsonInsert);
                //    var dJson2 = HttpPost($"{url}", dataJsonSelecteditem);
                //    item.MaSize = sizeId;
                //    //}
                //}
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }
    public async Task<bool> CommandSetXacDinh(string id, bool isXacDinh)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                //if (item.AType != AppType._type5)
                //{
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SendAsync", $"{isXacDinh}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETXACDINH", $"{isXacDinh}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandGetXacDinh(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                var isXacDinh = item.IsXacDinhLoaiThanhPham;
                //if (item.AType != AppType._type5)
                //{
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SendAsync", $"{isXacDinh}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETXACDINH", $"{isXacDinh}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetChieuXa(string id, string chieuXaId, string chieuXaName)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SETCHIEUXA", $"{chieuXaId}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETCHIEUXA", $"{chieuXaId}", $"{chieuXaName}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetChatLuong(string id, string chatLuongId, string chatLuongName)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "DESKTOP")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETCHATLUONG", $"{chatLuongId}");
                else if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "")
                        .SendAsync("SETCHATLUONG", $"{chatLuongId}", $"{chatLuongName}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetNhanVien(string id, string nhanVienId, string maHoSo, string nhanVienName)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            if (item.WKv == AppKV.Hq)
                return await HqFirmwareSend.IdentityAsync(item, (connection, token) =>
                    SendHqIdentityAsync(id, connection, nhanVienId, maHoSo, nhanVienName, token));
            try
            {
                if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SETNHANVIEN", $"{nhanVienId}",
                        $"{maHoSo}", $"{nhanVienName}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> SendHqIdentityAsync(string id, string connectionId, string employee,
        string employeeCode, string name, CancellationToken cancellation)
    {
        var item = Find(id);
        if (item == null || string.IsNullOrEmpty(connectionId) || item.ConnectionId != connectionId)
            return false;
        cancellation.ThrowIfCancellationRequested();
        if (item.MType == "DESKTOP") return true; // legacy desktop does not use SETNHANVIEN
        if (item.MType != "BOARD") return false;
        var ticketTrace = HqFirmwareSend.Current?.TicketTrace;
        var diagnostic = ticketTrace == null
            ? ScaleTraceJournal.Shared.Receive(item.MaXuong, id, "SignalR /chathub · SETNHANVIEN",
                connectionId, stage: "HUB_TX_START", target: "SETNHANVIEN", detail: "Thông tin nhân viên đã ẩn")
            : null;
        ticketTrace?.Mark("SETNHANVIEN_TX_START", "Thông tin nhân viên đã ẩn", target: "SETNHANVIEN");
        try
        {
            await hubContext.Clients.Client(connectionId)
                .SendAsync("SETNHANVIEN", employee, employeeCode, name, cancellation);
            ticketTrace?.Mark("SETNHANVIEN_TX_DONE", target: "SETNHANVIEN");
            diagnostic?.Mark("HUB_TX_DONE", target: "SETNHANVIEN");
        }
        catch (Exception ex)
        {
            ticketTrace?.Mark("SETNHANVIEN_TX_ERROR", ex.GetType().Name, target: "SETNHANVIEN");
            diagnostic?.Mark("HUB_TX_ERROR", ex.GetType().Name, target: "SETNHANVIEN");
            throw;
        }
        return true;
    }
    public async Task<bool> CommandSetNhanVienPhucVu(string id, string nhanVienId, string maHoSo)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SETNHANVIENPV", $"{nhanVienId}",
                        $"{maHoSo}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }
    /// <summary>
    /// Màu xanh lá
    /// </summary>
    /// <param name="id"></param>
    /// <returns></returns>
    /// <exception cref="Exception"></exception>
    public async Task<bool> CommandSUCCESS(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SUCCESS", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }
    /// <summary>
    /// Màu Cam
    /// </summary>
    /// <param name="id"></param>
    /// <returns></returns>
    /// <exception cref="Exception"></exception>
    public async Task<bool> CommandSUCCESS2(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SUCCESS2", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }
    /// <summary>
    /// Mau Xanh Dương
    /// </summary>
    /// <param name="id"></param>
    /// <returns></returns>
    /// <exception cref="Exception"></exception>
    public async Task<bool> CommandSUCCESS3(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SUCCESS3", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }
    public async Task<bool> CommandSUCCESS4(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                if (item.MType == "BOARD")
                    await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SUCCESS4", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }
    public async Task<bool> CommandGetNhanVien(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("GETNHANVIEN", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetWaiting(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SETWAITINGSTABLE", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSetUpdateTime(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                //var isChiSanLuong = item.IsChiSangLuong;
                var clock = DateTime.Now.ToString("yyyyMMddHHmmss");
                var diagnostic = item.WKv == AppKV.Hq
                    ? ScaleTraceJournal.Shared.Receive(item.MaXuong, id, "SignalR /chathub · SETTIME",
                        item.ConnectionId, stage: "HUB_TX_START", target: "SETTIME", detail: clock)
                    : null;
                await hubContext.Clients.Client(item.ConnectionId ?? "").SendAsync("SETTIME", clock);
                diagnostic?.Mark("HUB_TX_DONE", target: "SETTIME");


                //await hubContext.Clients.Client(item.ConnectionId ?? "")
                //        .SendAsync("SETCHISANLUONG", $"{isChiSanLuong}");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandBtnpTare(string id)
    {
        var connectionId = Find(id)?.ConnectionId;
        if (string.IsNullOrWhiteSpace(connectionId)) return false;
        await hubContext.Clients.Client(connectionId).SendAsync("btnptare", "");
        return true;
    }

    public async Task<bool> CommandBtnpZero(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "")
                    .SendAsync("btnpzero", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandBtnpMode(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "")
                    .SendAsync("btnpmode", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandBtnpEnter(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "")
                    .SendAsync("btnpenter", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandBtnpc(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "")
                    .SendAsync("btnpc", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandBtnpRestart(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "")
                    .SendAsync("btnprestart", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandBtnpRelease(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "")
                    .SendAsync("btnr", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> Commandrestartsystem(string id)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "")
                    .SendAsync("restartsystem", "");
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandGetDeviceInfos(string id)
    {
        var connectionId = Find(id, true)?.ConnectionId;
        if (string.IsNullOrWhiteSpace(connectionId)) return false;
        await hubContext.Clients.Client(connectionId).SendAsync("GETINFOS", "");
        return true;
    }

    public async Task<bool> CommandPhieuCanSync(string id, DateTime dateTime)
    {
        var rl = false;
        var item = Find(id);
        if (item != null && !string.IsNullOrWhiteSpace(item.ConnectionId))
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "")
                    .SendAsync("phieucansync", dateTime.ToString("yyyyMMdd"));
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandChamCongSync(string id, DateTime dateTime)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "")
                    .SendAsync("chamcongsync", dateTime.ToString("yyyyMMdd"));
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                throw;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandReSyncPhieuCan(string id, DateTime dateTime)
    {
        var result = false;
        var item = Find(id);
        if (item != null && !string.IsNullOrWhiteSpace(item.ConnectionId))
        {
            await hubContext.Clients.Client(item.ConnectionId ?? "")
                .SendAsync("ReSyncPhieuCan", dateTime.ToString("yyyyMMdd"));
            result = true;
        }

        return result;
    }

    public async Task<bool> CommandReSyncChamCong(string id, DateTime dateTime)
    {
        var result = false;
        var item = Find(id);
        if (item != null)
        {
            await hubContext.Clients.Client(item.ConnectionId ?? "")
                .SendAsync("ReSyncChamCong", dateTime.ToString("yyyyMMdd"));
            result = true;
        }

        return result;
    }

    public async Task<bool> CommandGetPhieuCanCountStatus0(string id, DateTime dateTime)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                await hubContext.Clients.Client(item.ConnectionId ?? "")
                    .SendAsync("GETPHIEUCANCOUNTSTATUS0", dateTime.ToString("yyyyMMdd"));
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                //return false;
                throw e;
            }

            rl = true;
        }

        return rl;
    }

    public async Task<bool> CommandSendMessageByConnectionId(string id, string MessStr)
    {
        var rl = false;

        try
        {
            await hubContext.Clients.Client(id ?? "")
                .SendAsync("Message", MessStr);
            rl = true;
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            return false;
            //throw e;
        }


        return rl;
    }

    public async Task ReloadCatalogAsync(CancellationToken cancellation = default)
    {
        await using var db = new Models.Repos.dbPMScontext();
        var catalog = await db.MayCans.AsNoTracking().OrderBy(x => x.Idx).ToListAsync(cancellation);
        ApplyCatalog(catalog);
    }

    public async Task LoadRecentHqAsync(MayCan machine, string workshop, CancellationToken cancellation = default)
    {
        if (machine.WKv != AppKV.Hq || string.IsNullOrWhiteSpace(workshop) ||
            !string.Equals(machine.MaXuong, workshop, StringComparison.OrdinalIgnoreCase)) return;
        var day = DateOnly.FromDateTime(ScaleWorkshopHistory.BusinessNow());
        var limit = Math.Clamp(VmApp.MaxRowsView, 1, 100);
        await using var db = new Models.Repos.dbPMScontext();
        var recent = await db.HqPhieuCans.AsNoTracking()
            .Where(x => x.MayCan == machine.Id && x.Ngay == day && x.MaXuong == workshop)
            .OrderByDescending(x => x.NgayGio).ThenByDescending(x => x.Id).Take(limit).ToListAsync(cancellation);
        lock (machine)
        {
            if (!ReferenceEquals(Find(machine.Id), machine) || machine.WKv != AppKV.Hq ||
                !string.Equals(machine.MaXuong, workshop, StringComparison.OrdinalIgnoreCase)) return;
            var merged = recent.Concat(machine.Items.OfType<HQ_PhieuCan>()
                    .Where(x => x.Ngay == day && string.Equals(x.MaXuong, workshop, StringComparison.OrdinalIgnoreCase)))
                .DistinctBy(x => x.Id).OrderByDescending(x => x.NgayGio).ThenByDescending(x => x.Id).Take(limit);
            machine.Items = new MvvmHelpers.ObservableRangeCollection<object>(merged.Cast<object>().ToList());
        }
        NotifyItemChanged(machine);
    }

    private void ApplyCatalog(IReadOnlyList<MayCan> catalog)
    {
        lock (_lock)
        {
            var ids = catalog.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var id in Items.Keys)
                if (!ids.Contains(id)) Remove(id);
            foreach (var item in catalog) AddorUpdate(item);
        }
    }

    public void Load()
    {
        try
        {
            var context = vmMain._dbContext;
            var constr = context.Database.GetConnectionString();
            var items = context.MayCans.AsNoTracking().OrderBy(x => x.Idx).ToList();
            var WKvs = items.Select(x => x.WKv).Distinct().ToList();
            var itemsTPDinhHinh = new List<PhieuCanTPDinhHinh>();
            var itemsBTPDinhHinh = new List<PhieuCanBTPDinhHinh>();
            var itemsTPFillet = new List<PhieuCanTPFillet>();
            var itemsBTPFilletv2 = new List<PhieuCanBTPFilletv2>();
            var itemsTPFilletv2 = new List<PhieuCanTPFilletv2>();
            var itemsXepKhuon = new List<PhieuCanChinhXepKhuon>();
            var itemsNguyenLieu = new List<PhieuCanNguyenLieu>();
            var itemsXepKhuonPhu = new List<PhieuCanPhuXepKhuon>();
            var itemsXepKhuonRaCoi = new List<PhieuCanRaCoi>();
            var itemsXepKhuonKXL = new List<PhieuCanXepKhuonKHC>();
            var itemsXepKhuonBlock = new List<PhieuCanXepKhuonBlock>();
            var itemsPhuPham = new List<PhieuCanPhuPham>();
            var itemsPhuPhamv2 = new List<PhieuCanPhuPhamv2>();
            foreach (var appKv in WKvs)
                switch (appKv)
                {
                    case AppKV.Main:
                        break;
                    case AppKV.DauAo:
                        break;
                    case AppKV.NguyenLieu:
                        {
                            var _items = vmMain.VmPhieuCanNguyenLieu.GetsLast<PhieuCanNguyenLieu>(VmApp.DateTimeNow,
                                VmApp.MaxRowsView);
                            if (_items.Count > 0) itemsNguyenLieu.AddRange(_items);
                            break;
                        }
                    case AppKV.BTPFillet:
                        break;
                    case AppKV.TPFillet:
                        {
                            var _items = vmMain.VmPhieuCanTPFillet.GetsLast<PhieuCanTPFillet>(VmApp.DateTimeNow,
                                VmApp.MaxRowsView);
                            if (_items.Count > 0) itemsTPFillet.AddRange(_items);
                            break;
                        }
                    case AppKV.BTPFilletv2:
                        {
                            var _items = vmMain.VmPhieuCanBtpFilletv2.GetsLast<PhieuCanBTPFilletv2>(VmApp.DateTimeNow,
                                VmApp.MaxRowsView);
                            if (_items.Count > 0) itemsBTPFilletv2.AddRange(_items);
                            break;
                        }
                    case AppKV.TPFilletv2:
                        {
                            var _items = vmMain.VmPhieuCanTpFilletv2.GetsLast<PhieuCanTPFilletv2>(VmApp.DateTimeNow,
                                VmApp.MaxRowsView);
                            if (_items.Count > 0) itemsTPFilletv2.AddRange(_items);
                            break;
                        }
                    case AppKV.PhuPham:
                        {
                            var _items = vmMain.VmPhieuCanPhuPham.GetsLast<PhieuCanPhuPham>(VmApp.DateTimeNow,
                                VmApp.MaxRowsView);
                            if (_items.Count > 0) itemsPhuPham.AddRange(_items);
                            break;
                        }
                    case AppKV.BTPDinhHinh:
                        {
                            var _items = vmMain.VmPhieuCanBTPDinhHinh.GetsLast<PhieuCanBTPDinhHinh>(VmApp.DateTimeNow,
                                VmApp.MaxRowsView);
                            if (_items.Count > 0) itemsBTPDinhHinh.AddRange(_items);
                            break;
                        }
                    case AppKV.TPDinhHinh:
                        {
                            var _items = vmMain.VmPhieuCanTPDinhHinh.GetsLast<PhieuCanTPDinhHinh>(VmApp.DateTimeNow,
                                VmApp.MaxRowsView);
                            if (_items.Count > 0) itemsTPDinhHinh.AddRange(_items);
                            break;
                        }
                    case AppKV.XepKhuon:
                        {
                            var _items = vmMain.VmPhieuCanChinhXepKhuon.GetsLast<PhieuCanChinhXepKhuon>(VmApp.DateTimeNow,
                                VmApp.MaxRowsView);
                            if (_items.Count > 0) itemsXepKhuon.AddRange(_items);
                            break;
                        }
                    case AppKV.BaoTu:
                        break;
                    case AppKV.CaoThit:
                        break;
                    case AppKV.XepKhuonRaCoi:
                        {
                            var _items = vmMain.VmPhieuCanRaCoi.GetsLast<PhieuCanRaCoi>(VmApp.DateTimeNow,
                                VmApp.MaxRowsView);
                            if (_items.Count > 0) itemsXepKhuonRaCoi.AddRange(_items);

                            break;
                        }
                    case AppKV.XepKhuonPhu:
                        {
                            var _items = vmMain.VmPhieuCanPhuXepKhuon.GetsLast<PhieuCanPhuXepKhuon>(VmApp.DateTimeNow,
                                VmApp.MaxRowsView);
                            if (_items.Count > 0) itemsXepKhuonPhu.AddRange(_items);
                            break;
                        }
                    case AppKV.XepKhuonKXL:
                        {
                            var _items = vmMain.VmPhieuCanXepKhuonKXL.GetsLast<PhieuCanXepKhuonKHC>(VmApp.DateTimeNow,
                                VmApp.MaxRowsView);
                            if (_items.Count > 0) itemsXepKhuonKXL.AddRange(_items);
                            break;
                        }

                    case AppKV.PhuPhamv2:
                        {
                            var _items = vmMain.VmPhieuCanPhuPhamv2.GetsLast<PhieuCanPhuPhamv2>(VmApp.DateTimeNow,
                                VmApp.MaxRowsView);
                            if (_items.Count > 0) itemsPhuPhamv2.AddRange(_items);
                            break;
                        }
                    case AppKV.Hq:
                        break; // Load recent HQ tickets only when that card is expanded.
                    case AppKV.XepKhuonBlock:
                        {
                            var _items = vmMain.VmPhieuCanXepKhuonBlock.GetsLast<PhieuCanXepKhuonBlock>(VmApp.DateTimeNow,
                                VmApp.MaxRowsView);
                            if (_items.Count > 0) itemsXepKhuonBlock.AddRange(_items);
                            break;
                        }
                    default:
                        throw new ArgumentOutOfRangeException();
                }

            foreach (var mayCan in items)
                switch (mayCan.WKv)
                {
                    case AppKV.Main:
                        break;
                    case AppKV.DauAo:
                        break;
                    case AppKV.NguyenLieu:
                        {
                            var _items = itemsNguyenLieu.Where(x => x.MaMayTinhCan == mayCan.Id).ToList();
                            if (_items.Count > 0)
                            {
                                mayCan.Items.AddRange(_items);
                                mayCan.TongSoRo = itemsNguyenLieu.Count;
                                mayCan.TongTrongLuong = itemsNguyenLieu.Sum(x => x.TrongLuong ?? 0);
                            }

                            break;
                        }
                    case AppKV.BTPFillet:
                        break;
                    case AppKV.TPFillet:
                        {
                            var _items = itemsTPFillet.Where(x => x.MaMayTinhCan == mayCan.Id).ToList();
                            if (_items.Count > 0)
                            {
                                mayCan.Items.AddRange(_items);
                                mayCan.TongSoRo = itemsTPFillet.Count;
                                mayCan.TongTrongLuong = itemsTPFillet.Sum(x => x.TrongLuong ?? 0);
                            }

                            break;
                        }
                    case AppKV.BTPFilletv2:
                        {
                            var _items = itemsBTPFilletv2.Where(x => x.MaMayCan == mayCan.Id).ToList();
                            if (_items.Count > 0)
                            {
                                mayCan.Items.AddRange(_items);
                                mayCan.TongSoRo = itemsBTPFilletv2.Count;
                                mayCan.TongTrongLuong = itemsBTPFilletv2.Sum(x => x.TrongLuong);
                            }

                            break;
                        }
                    case AppKV.TPFilletv2:
                        {
                            var _items = itemsTPFilletv2.Where(x => x.MaMayCan == mayCan.Id).ToList();
                            if (_items.Count > 0)
                            {
                                mayCan.Items.AddRange(_items);
                                mayCan.TongSoRo = itemsTPFilletv2.Count;
                                mayCan.TongTrongLuong = itemsTPFilletv2.Sum(x => x.TrongLuongTra);
                            }

                            break;
                        }
                    case AppKV.PhuPham:
                        {
                            var _items = itemsPhuPham.Where(x => x.MaMayTinhCan == mayCan.Id).ToList();
                            if (_items.Count > 0)
                            {
                                mayCan.Items.AddRange(_items);
                                mayCan.TongSoRo = itemsPhuPham.Count;
                                mayCan.TongTrongLuong = itemsPhuPham.Sum(x => x.TrongLuong ?? 0);
                            }

                            break;
                        }
                    case AppKV.BTPDinhHinh:
                        {
                            var _items = itemsBTPDinhHinh.Where(x => x.MaMayCan == mayCan.Id).ToList();
                            if (_items.Count > 0)
                            {
                                mayCan.Items.AddRange(_items);
                                mayCan.TongSoRo = itemsBTPDinhHinh.Count;
                                mayCan.TongTrongLuong = itemsBTPDinhHinh.Sum(x => x.TrongLuong);
                            }

                            break;
                        }
                    case AppKV.TPDinhHinh:
                        {
                            var _items = itemsTPDinhHinh.Where(x => x.MaMayCan == mayCan.Id).ToList();
                            if (_items.Count > 0)
                            {
                                mayCan.Items.AddRange(_items);
                                mayCan.TongSoRo = itemsTPDinhHinh.Count;
                                mayCan.TongTrongLuong = itemsTPDinhHinh.Sum(x => x.TrongLuongTra);
                            }

                            break;
                        }
                    case AppKV.XepKhuon:
                        {
                            var _items = itemsXepKhuon.Where(x => x.MaMayCan == mayCan.Id).ToList();
                            if (_items.Count > 0)
                            {
                                mayCan.Items.AddRange(_items);
                                mayCan.TongSoRo = itemsXepKhuon.Count;
                                mayCan.TongTrongLuong = itemsXepKhuon.Sum(x => x.TrongLuong);
                            }

                            break;
                        }

                    case AppKV.BaoTu:
                        break;
                    case AppKV.CaoThit:
                        break;
                    case AppKV.XepKhuonRaCoi:
                        {
                            var _items = itemsXepKhuonRaCoi.Where(x => x.MayCan == mayCan.Id).ToList();
                            if (_items.Count > 0)
                            {
                                mayCan.Items.AddRange(_items);
                                mayCan.TongSoRo = itemsXepKhuonRaCoi.Count;
                                mayCan.TongTrongLuong = itemsXepKhuonRaCoi.Sum(x => x.TrongLuong);
                            }

                            break;
                        }
                    case AppKV.XepKhuonPhu:
                        {
                            var _items = itemsXepKhuonPhu.Where(x => x.MaMayCan == mayCan.Id).ToList();
                            if (_items.Count > 0)
                            {
                                mayCan.Items.AddRange(_items);
                                mayCan.TongSoRo = itemsXepKhuonPhu.Count;
                                mayCan.TongTrongLuong = itemsXepKhuonPhu.Sum(x => x.TrongLuong);
                            }

                            break;
                        }
                    case AppKV.XepKhuonKXL:
                        {
                            var _items = itemsXepKhuonKXL.Where(x => x.MaMayCan == mayCan.Id).ToList();
                            if (_items.Count > 0)
                            {
                                mayCan.Items.AddRange(_items);
                                mayCan.TongSoRo = itemsXepKhuonKXL.Count;
                                mayCan.TongTrongLuong = itemsXepKhuonKXL.Sum(x => x.TrongLuong);
                            }

                            break;
                        }
                    case AppKV.XepKhuonBlock:
                        {
                            var _items = itemsXepKhuonBlock.Where(x => x.MaMayCan == mayCan.Id).ToList();
                            if (_items.Count > 0)
                            {
                                mayCan.Items.AddRange(_items);
                                mayCan.TongSoRo = itemsXepKhuonBlock.Count;
                                mayCan.TongTrongLuong = itemsXepKhuonBlock.Sum(x => x.TrongLuong);
                            }

                            break;
                        }
                    case AppKV.PhuPhamv2:
                        {
                            var _items = itemsPhuPhamv2.Where(x => x.MaMayCan == mayCan.Id).ToList();
                            if (_items.Count > 0)
                            {
                                mayCan.Items.AddRange(_items);
                                mayCan.TongSoRo = itemsPhuPhamv2.Count;
                                mayCan.TongTrongLuong = itemsPhuPhamv2.Sum(x => x.TrongLuong);
                            }

                            break;
                        }
                    case AppKV.Hq:
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }

            ApplyCatalog(items);
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            throw;
        }
    }

    public void Update(string id, AppKV wKv, AppType aType, string xuongId)
    {
        try
        {
            using var context = new Models.Repos.dbPMScontext();
            context.Database.SetConnectionString(vmMain._dbContext.Database.GetConnectionString());
            using var transaction = context.Database.BeginTransaction();
            var resource = "ScaleWorkshop:" + id;
            context.Database.ExecuteSqlInterpolated($@"DECLARE @result int;
                EXEC @result=sys.sp_getapplock @Resource={resource},@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
                IF @result<0 THROW 51001,N'Không thể khóa lịch sử xưởng của cân.',1;");
            var item = context.MayCans.FirstOrDefault(x => x.Id == id);
            if (item != null)
            {
                var previous = context.LichSuXuongMayCans.Where(x => x.MayCan == id)
                    .OrderByDescending(x => x.TuThoiGian).FirstOrDefault();
                if (previous == null || !string.Equals(previous.MaXuong, xuongId, StringComparison.OrdinalIgnoreCase))
                {
                    var now = ScaleWorkshopHistory.BusinessNow();
                    now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
                    if (previous != null && previous.TuThoiGian >= now)
                        throw new InvalidOperationException("Cân vừa đổi xưởng trong giây này. Vui lòng thử lại sau.");
                    context.LichSuXuongMayCans.Add(new LichSuXuongMayCan { MayCan = id, MaXuong = xuongId, TuThoiGian = now });
                }
                item.WKv = wKv;
                item.AType = aType;
                item.MaXuong = xuongId;
                context.MayCans.Update(item);
                context.SaveChanges();
                transaction.Commit();
            }
        }

        catch (Exception e)
        {
            Console.WriteLine(e);
            throw;
        }
    }
    public async Task<bool> CommandSendMess(string id, string mess)
    {
        var rl = false;
        var item = Find(id);
        if (item != null)
        {
            try
            {
                var data = new DataLiteRes
                {
                    IsDataAction = 0,
                    MessStr = mess
                };
                var dataJson = JsonConvert.SerializeObject(data);
                var dataTranfer = new DataTranfer
                {
                    Data = dataJson,
                    IsError = false
                };
                var dataToSend = JsonConvert.SerializeObject(dataTranfer);
                await hubContext.Clients.Client(item.ConnectionId ?? "")
                    .SendAsync("ReceiveData", "LITE", dataToSend);
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                return false;
            }

            rl = true;
        }

        return rl;
    }

    #endregion

    public void CommandSetThanhPham(string id, string thanhPhamId)
    {
    }

    public List<T> GetItems<T>(AppKV akv)
    {
        var result = new List<T>();

        foreach (var mayCan in Items.Values)
        {
            if (mayCan.WKv != akv) continue;

            foreach (var item in mayCan.Items)
                if (item is T typedItem)
                    result.Add(typedItem);
        }

        return result;
    }

    public void Update2(MayCan mayCan)
    {
        // for (var i = 0; i < Items.Count; i++)
        // {
        //     var item = Items[i];
        //     if (item.Id == mayCan.Id)
        //     {
        //         item.MType = mayCan.MType;
        //         item.WKv = mayCan.WKv;
        //         item.AType = mayCan.AType;
        //         item.Items = mayCan.Items;
        //         item.DisplayName = mayCan.DisplayName;
        //         item.SCode = mayCan.SCode;
        //         item.Par1 = mayCan.Par1;
        //         item.Par2 = mayCan.Par2;
        //         item.Par3 = mayCan.Par3;
        //         item.Par4 = mayCan.Par4;
        //         item.Idx = mayCan.Idx;
        //         item.MaXuong = mayCan.MaXuong;
        //         item.IsSuDungMauThanhPham = mayCan.IsSuDungMauThanhPham;
        //     }
        // }
        AddorUpdate(mayCan);

        // OnItemChanged();
    }
}
