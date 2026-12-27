using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using MvvmHelpers;
using Newtonsoft.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;
using Models.Repos;
using Models.Repos.Models;
using Newtonsoft.Json.Linq;
using PMSHub.Controllers;
using PMSHub.Components.Pages;
using PMSHub.ReportImport;
using Services;
using Vars;
using Vars.Hubs;
using ViewModels.Repos.Hubs.IServices;

if (args.FirstOrDefault() == "--journal-child")
{
    await TicketJournalChecks.RunChildAsync(args);
    return;
}
if (args.Contains("--journal-only"))
{
    if (!args.Contains("--sql-localdb")) throw new Exception("--journal-only requires --sql-localdb.");
    Console.WriteLine($"PASS: {await TicketJournalChecks.RunAsync()} ticket journal checks; SQL LocalDB riêng.");
    return;
}

var checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception("FAIL: " + name);
    checks++;
    Console.WriteLine("PASS: " + name);
}
async Task CheckSyncNotice(ScaleReportSync.Report report, ScaleReportCsvMerge.Result result, string expected)
{
    string? published = null;
    var page = new ScaleReportImport();
    var callback = EventCallback.Factory.Create<string>(new object(), message => { published = message; });
    typeof(ScaleReportImport).GetProperty(nameof(ScaleReportImport.OnEmbeddedSyncCompleted))!.SetValue(page, callback);
    var notify = typeof(ScaleReportImport).GetMethod("NotifyEmbeddedCompletedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
    await (Task)notify.Invoke(page, new object[] { report, result })!;
    Check(published == expected, "Thông báo gửi sang ô máy cân: " + (published ?? "<không có>"));
}
JObject Payload(string time = "20261022154059") => JObject.Parse($$"""
    {"Id":"7779520.{{time}}","STT":0,"NgayGio":"{{time}}","MayCan":"7779520","MaLo":"L01",
     "MaSize":"20X20","MaThanhPham":"LVT2","MaNhanVien":"0030","TrongLuongNhan":"1.400",
     "TrongLuongTra":"1.400","TrongLuongTare":"0.000","TheId":"0003162457","TheChucNang":"",
     "Ngay":"20261022","MaLoaiNguyenLieu":"DuaLUOI","MaNhaCungCap":"","MaKhachHangTP2":"",
     "LoaiGiaoDich":"","BienSo":"","TTXe":0}
    """);
HQ_PhieuCan Parse(JObject p) => HqHttpBackupWriter.Parse(p, "7779520");
var sample = Parse(Payload());
var ipScale = new MayCan { Id = "7779520", IPAddr = "10.154.59.92" };
var infoRequests = 0;
var canRespond = true;
var ipMachines = Proxy<IMayCansService>((method, _) =>
{
    if (method.Name == "Find") return ipScale;
    if (method.Name != "CommandGetDeviceInfos") throw new InvalidOperationException(method.Name);
    infoRequests++;
    if (canRespond) ipScale.IPAddr = "10.154.59.93";
    return Task.FromResult(canRespond);
});
static bool CanDownload(string? address) => ScaleReportSync.TryGetReportAddress(address, out _);
Check(await DeviceSettingsAddress.GetOrRequestAsync(ipMachines, ipScale.Id, CanDownload) == "10.154.59.92" && infoRequests == 0,
    "IP hợp lệ dùng ngay, không gửi GETINFOS");
ipScale.IPAddr = null;
Check(await DeviceSettingsAddress.GetOrRequestAsync(ipMachines, ipScale.Id, CanDownload) == "10.154.59.93" && infoRequests == 1,
    "Thiếu IP thì gửi GETINFOS và dùng IP cân trả về");
ipScale.IPAddr = null; canRespond = false;
Check(await DeviceSettingsAddress.GetOrRequestAsync(ipMachines, ipScale.Id, CanDownload) == null && infoRequests == 2,
    "Cân không kết nối thì không dùng IP giả và không bắt đầu tải");
var legacyHttp=Payload();legacyHttp.Remove("MaLoaiNguyenLieu");
Check(Parse(legacyHttp).MaLoaiNguyenLieu=="","HTTP firmware cũ chuyển mã nguyên liệu thiếu sang bước đối chiếu SQL");
var oldCsv = ScaleReportCsv.Read("Id,Ngày Giờ,Lô,Mã Nhân Viên,Thành Phẩm,Size,Trọng Lượng,Trọng Lượng Tare,Mã Thẻ\n" +
    "7779520.20261022154059,2026-10-22 15:40:59,L01,0030,LVT2,20X20,1.4,0,0003162457");
var legacyReport = ScaleReportCsv.Build(oldCsv, new Dictionary<string,string>{{"LVT2","LVT2"}},
    new Dictionary<string,string>{{"20X20","20X20"}}, new Dictionary<string,string>());
Check(ScaleReportSync.Validate(legacyReport).Single().MaLoaiNguyenLieu=="","CSV cũ thiếu cột nguyên liệu vẫn đọc được");
((JObject)legacyReport.Rows[0]).Remove("MaLoaiNguyenLieu");
Check(ScaleReportSync.Validate(legacyReport).Single().MaLoaiNguyenLieu=="","API báo cáo cũ không có trường nguyên liệu vẫn đọc được");
var snapshot = ScaleReportSync.ReadSnapshotCsv(legacyReport, ScaleReportSync.CreateSnapshotCsv(legacyReport));
var stagedTicket = ScaleReportSync.Validate(snapshot).Single();
Check(stagedTicket.Id == sample.Id && stagedTicket.TheId == sample.TheId && stagedTicket.TrongLuong == sample.TrongLuong &&
    stagedTicket.MaLoaiNguyenLieu == "", "CSV nguồn giữ Id, số 0 đầu mã thẻ, kg và trường nguyên liệu thiếu");
var morning = Parse(Payload("20261022102001")); morning.MaLoaiNguyenLieu = "XOAI";
var afternoon = Parse(Payload("20261022130000")); afternoon.MaLoaiNguyenLieu = "THANHLONG";
HQ_PhieuCan[] references = [morning, afternoon];
Check(ScaleReportCsvMerge.FindNearest(references, morning.NgayGio.AddSeconds(332)) == morning,
    "CSV cũ lấy mã của phiếu SQL gần giờ cân nhất");
Check(ScaleReportCsvMerge.FindNearest(references, afternoon.NgayGio.AddSeconds(-1)) == afternoon,
    "Tìm tham chiếu cả hai phía thời điểm cân");
Check(ScaleReportCsvMerge.FindNearest([], morning.NgayGio) == null,
    "Không có tham chiếu thì không tự gán nguyên liệu");
Check(sample.Id == "7779520.20261022154059" && sample.MaNhanVien == "0030" && sample.TheId == "0003162457" &&
    sample.NgayGio == new DateTime(2026,10,22,15,40,59) && sample.TrongLuong == 1.4m && sample.MaThanhPham == "LVT2",
    "Đúng payload firmware thiếu Stated: giữ nguyên Id/giờ/thẻ/mã/ký");
Check(sample.Ngay == new DateOnly(2026,10,22) && sample.MaXuong == "", "Không gán xưởng hiện tại lúc parse");
var legacyId = Payload(); legacyId["Id"] = "7779520.20000101000100";
Check(Parse(legacyId).Id == (string)legacyId["Id"]!, "Không đổi Id lịch sử do firmware từng sai đồng hồ");
var numeric = Payload(); numeric["TrongLuongNhan"] = 1.4m; numeric["TrongLuongTare"] = .71m;
Check(Parse(numeric).TrongLuong == 1.4m && Parse(numeric).TrongLuongTare == .71m, "Nhận số hoặc chuỗi số bất biến văn hóa");
numeric["TrongLuongNhan"] = .5m;
Check(Parse(numeric).TrongLuong == .5m, "Kg đã là net: không trừ bì hay yêu cầu net >= bì");
var originalCulture=System.Globalization.CultureInfo.CurrentCulture;
try
{
    System.Globalization.CultureInfo.CurrentCulture=System.Globalization.CultureInfo.GetCultureInfo("vi-VN");
    Check(Parse(numeric).TrongLuong==.5m && Parse(Payload()).TrongLuong==1.4m,
        "Số/chuỗi kg không phụ thuộc server dùng dấu phẩy vi-VN");
}
finally { System.Globalization.CultureInfo.CurrentCulture=originalCulture; }
var explicitSt = Payload(); explicitSt["Stated"] = "ST";
Check(Parse(explicitSt).TrongLuong == 1.4m, "HTTP vẫn nhận ST nếu được gửi rõ");
var onlineMissing = new DataLite { Id=sample.Id,NgayGio="20261022154059",TheId=sample.TheId,TrongLuong=1.4m };
Check(HqOnlineWeightWriter.RequestError(onlineMissing) != null, "Online vẫn từ chối thiếu ST");

var invalid = new List<JObject>();
foreach (var state in new JToken[] { "US", "", "st", "UNKNOWN", JValue.CreateNull(), new JArray("ST") })
{
    var p = Payload(); p["Stated"] = state; invalid.Add(p);
}
foreach (var (field, value) in new (string,JToken)[]
{
    ("TrongLuongNhan",0m),("TrongLuongNhan",-1m),("TrongLuongNhan","abc"),("TrongLuongNhan","1,400"),
    ("TrongLuongNhan",1.4001m),("TrongLuongNhan",1000000000000000m),("TrongLuongNhan",new JArray(1)),
    ("TrongLuongTare",-.1m),("TrongLuongTare","bad"),("TrongLuongTare",.0001m),
    ("NgayGio","bad"),("NgayGio","20991022154059"),("MayCan","OTHER"),("Id",new string('X',101)),
    ("Id","7779460.20261022154059"),
    ("STT","0.1"),("MaNhanVien",""),("MaThanhPham",new JObject()),("MaLo",new string('L',51))
}) { var p=Payload(); p[field]=value; invalid.Add(p); }
foreach (var field in new[] { "Id","NgayGio","TheId","MaLo","MaSize","MaThanhPham","MaNhanVien","TrongLuongNhan" })
{ var p=Payload(); p.Remove(field); invalid.Add(p); }
foreach (var p in invalid)
{
    var rejected=false;
    try { Parse(p); } catch (ArgumentException) { rejected=true; }
    Check(rejected,"Từ chối payload không hợp lệ trước SQL: " + invalid.IndexOf(p));
}

if (args.Contains("--sql-localdb"))
{
    var database="RCQ_HttpBackupTest_"+Guid.NewGuid().ToString("N");
    var connection=@"Server=(localdb)\MSSQLLocalDB;Database="+database+";Integrated Security=True;TrustServerCertificate=True";
    using var schema=new SchemaDb(connection);
    try
    {
        schema.Database.EnsureCreated();
        schema.Add(new LichSuXuongMayCan {MayCan="7779520",MaXuong="1",TuThoiGian=new DateTime(2026,10,1)});
        schema.SaveChanges();
        var machine=new MayCan {Id="7779520",DisplayName="TEST",WKv=AppKV.Hq,MaXuong="99"};
        var uiAdds=0; var uiFails=false; var registered=true; var opened=0;
        var machines=Proxy<IMayCansService>((m,a)=>m.Name switch
        {
            "Find" => registered && (string?)a![0]==machine.Id ? machine : null,
            "AddItem" => Add(), "NotifyItemChanged" => Notify(), "CommandSetNhanVien" => Task.FromResult(true),
            _ => throw new Exception("Unexpected service: "+m.Name)
        });
        object? Add() { Interlocked.Increment(ref uiAdds); if(uiFails) throw new Exception("TEST_UI_AFTER_COMMIT"); return null; }
        object? Notify() { if(uiFails) throw new Exception("TEST_UI_AFTER_COMMIT"); return null; }
        var main=Proxy<IMainService>((_,_)=>throw new Exception("Không được DAO/query trên kết nối riêng"));
        TestController Controller()=>new(machines,main,()=> {Interlocked.Increment(ref opened);return new TestDb(connection,schema.Model);});
        IActionResult Send(JObject p,bool silent=false)=>silent ? Controller().PostSilent(p) : Controller().Post(p);
        int Status(IActionResult r)=>((ObjectResult)r).StatusCode??200;
        JObject Body(IActionResult r)=>JObject.FromObject(((ObjectResult)r).Value!);
        foreach(var p in invalid)
        {
            var before=opened;
            Check(Status(Send(p))==400 && Status(Send(p,true))==400 && opened==before,
                "Hai action trả 400 trước SQL cho dữ liệu sai: "+invalid.IndexOf(p));
        }
        registered=false;
        Check(Status(Send(Payload()))==400 && Status(Send(Payload(),true))==400 && opened==0,
            "Máy chưa đăng ký không được HTTP 200 giả");
        registered=true;
        Check(Status(Controller().Post("{"))==400 && Status(Controller().PostSilent("{"))==400,
            "JSON hỏng không được HTTP 200");

        var oldWorkshopPayload=Payload();
        oldWorkshopPayload["MaXuong"]=machine.MaXuong;
        var first=Send(oldWorkshopPayload);
        Check(Status(first)==200 && (bool?)Body(first)["duplicated"]==false,"POST HTTP 200 sau COMMIT phiếu thiếu ST");
        var saved=schema.Set<HQ_PhieuCan>().AsNoTracking().Single();
        Check(saved.Id==sample.Id && saved.MaXuong=="1" && saved.MaNhanVien=="0030" && saved.TrongLuong==1.4m,
            "Kết nối khác thấy phiếu đúng sau HTTP 200; xưởng lịch sử 1, không lấy hiện tại 99");
        Check(uiAdds==0,"Phiếu của xưởng cũ không xuất hiện trong danh sách cân tại xưởng mới");
        Check(!machine.IsStated,"Phiếu xưởng cũ không tô xanh số cân đang hiển thị ở xưởng mới");
        foreach(var silent in new[]{false,true})
        {
            var replay=Send(Payload(),silent);
            Check(Status(replay)==200 && (bool?)Body(replay)["duplicated"]==true && schema.Set<HQ_PhieuCan>().Count()==1 && uiAdds==0,
                "Gửi lại cùng Id xác nhận, không INSERT/UI cộng lại: "+silent);
        }
        var legacyReplay=Payload();legacyReplay.Remove("MaLoaiNguyenLieu");
        var legacyAck=Send(legacyReplay);
        Check(Status(legacyAck)==200 && (bool?)Body(legacyAck)["duplicated"]==true && schema.Set<HQ_PhieuCan>().Count()==1,
            "Firmware cũ thiếu nguyên liệu: xác nhận phiếu cùng Id đã lưu mà không ghi đè");
        var unknownLegacy=Payload("20261022154058");unknownLegacy.Remove("MaLoaiNguyenLieu");
        Check(Status(Send(unknownLegacy))==400 && schema.Set<HQ_PhieuCan>().Count()==1,
            "Firmware cũ thiếu nguyên liệu và không có Id: không mượn từ phiếu gần đó");
        var unmatchedReportRow = (JObject)legacyReport.Rows[0].DeepClone();
        unmatchedReportRow["Id"] = "7779520.20261022154058";
        unmatchedReportRow["NgayGio"] = "20261022154058";
        var rejectedReport = legacyReport with { Rows = new JArray(unmatchedReportRow) };
        using (var importDb = new TestDb(connection, schema.Model))
        {
            try
            {
                await ScaleReportSync.ReplaceAsync(importDb, rejectedReport, "1", Path.GetTempPath());
                Check(false, "Báo cáo cũ không được thay dữ liệu khi không tìm thấy Id");
            }
            catch (ArgumentException ex)
            {
                Check(ex.Message.Contains("7779520.20261022154058") &&
                    schema.Set<HQ_PhieuCan>().AsNoTracking().Single().MaLoaiNguyenLieu == "DuaLUOI",
                    "Id không tồn tại: báo đúng phiếu và giữ nguyên dữ liệu SQL");
            }
        }
        foreach(var (field,value) in new (string,JToken)[]
        {
            ("STT",1),("TheId","OTHER"),("MaNhanVien","OTHER"),("TrongLuongNhan",1.41m),
            ("TrongLuongTare",.1m),("NgayGio","20261022154100"),("MaLo","OTHER"),
            ("MaSize","OTHER"),("MaThanhPham","OTHER"),("MaLoaiNguyenLieu","OTHER")
        })
        {
            var p=Payload();p[field]=value;
            Check(Status(Send(p))==400 && schema.Set<HQ_PhieuCan>().Count()==1,"Cùng Id khác nội dung không được ACK/ghi đè: "+field);
        }
        var second=Send(Payload("20261022154146"));
        Check(Status(second)==200 && schema.Set<HQ_PhieuCan>().Count()==2,"Hai phiếu trong ảnh cách 47s đều lưu được");
        var closeFirst = Payload("20261023080159"); closeFirst["TrongLuongNhan"] = 0.180m;
        var closeSecond = Payload("20261023080213"); closeSecond["TrongLuongNhan"] = 0.180m;
        Check(Status(Send(closeFirst)) == 200 && Status(Send(closeSecond, true)) == 200,
            "Hai lượt thật cùng cân/thẻ, cùng 0,180 kg cách 14 giây đều trả HTTP 200");
        var closeFirstId = (string)closeFirst["Id"]!;
        var closeSecondId = (string)closeSecond["Id"]!;
        var closeRows = schema.Set<HQ_PhieuCan>().AsNoTracking()
            .Where(x => x.Id == closeFirstId || x.Id == closeSecondId).ToList();
        Check(closeRows.Count == 2 && closeRows.Sum(x => x.TrongLuong) == 0.360m,
            "Hai Id được lưu đủ và tổng SQL là 0,360 kg");
        var replayClose = Send(closeSecond, true);
        Check(Status(replayClose) == 200 && (bool?)Body(replayClose)["duplicated"] == true &&
            schema.Set<HQ_PhieuCan>().Count(x => x.Id == closeSecondId) == 1,
            "Gửi lại Id thứ hai không tạo thêm bản ghi");

        var races=await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Task.Run(()=>Send(Payload("20261022154300")))));
        Check(races.All(x=>Status(x)==200) && races.Count(x=>(bool?)Body(x)["duplicated"]==false)==1,
            "Tám HTTP request cùng Id đồng thời: một INSERT, mọi retry hợp lệ HTTP 200");
        Check(schema.Set<HQ_PhieuCan>().Count(x=>x.Id=="7779520.20261022154300")==1,"SQL chỉ một dòng sau đua HTTP");
        var closeIds=await Task.WhenAll(new[]{"20261022154400","20261022154401"}.Select(t=>Task.Run(()=>Send(Payload(t)))));
        Check(closeIds.All(x=>Status(x)==200 && (bool?)Body(x)["duplicated"]==false) &&
            schema.Set<HQ_PhieuCan>().Count(x=>x.Id=="7779520.20261022154400" || x.Id=="7779520.20261022154401")==2,
            "Hai Id khác nhau gửi đồng thời, cùng nội dung, đều được lưu");

        machine.MaXuong="1";
        uiFails=true;
        Check(Status(Send(Payload("20261022154500")))==200 && schema.Set<HQ_PhieuCan>().Any(x=>x.Id=="7779520.20261022154500"),
            "Lỗi AddItem sau COMMIT không biến phiếu đã lưu thành HTTP 400");
        Check(Status(Send(Payload("20261022154600"),true))==200,"Lỗi Notify sau COMMIT không làm PostSilent báo thất bại");
        Check(machine.IsStated && machine.TrongLuong==1.4m,"Ô trọng lượng nhận cờ xanh sau HTTP COMMIT thành công");
        uiFails=false;
        machine.IsStated=false;
        schema.Database.ExecuteSqlRaw("ALTER TABLE dbo.HQ_PhieuCan ADD CONSTRAINT CK_HttpBackupTest CHECK (STT <> -999)");
        var sqlFail=Payload("20261022154700");sqlFail["STT"]=-999;
        var failure=Send(sqlFail);
        Check(Status(failure)==503 && (string?)Body(failure)["SaveStatus"]==HqOnlineResponse.Unknown &&
            !schema.Set<HQ_PhieuCan>().Any(x=>x.Id==(string)sqlFail["Id"]!),"SQL lỗi rollback, không ACK hoặc giả đã lưu");
        Check(!machine.IsStated,"SQL không lưu thì không bật màu xanh");
        machine.MaXuong="99";
        Check(!Body(failure).ToString().Contains("CK_HttpBackupTest"),"Không lộ chi tiết lỗi SQL trong response");
        sqlFail["STT"]=0;
        Check(Status(Send(sqlFail))==200,"Retry Id gốc sau lỗi ghi không bị kẹt khóa");
        var noHistory=Payload("20260930100000");
        noHistory["MaXuong"]=machine.MaXuong;
        Check(Status(Send(noHistory))==400 && !schema.Set<HQ_PhieuCan>().Any(x=>x.Id==(string)noHistory["Id"]!),
            "Không đoán xưởng hiện tại cho phiếu trước mốc lịch sử");

        var cross=Payload("20261022154800");
        var live=new DataLite {Id=(string)cross["Id"]!,NgayGio=(string)cross["NgayGio"]!,TheId=sample.TheId,
            TrongLuong=1.4m,TrongLuongTare=0,Stated="ST"};
        var onlineTask=Task.Run(async()=>
        {
            using var db=new TestDb(connection,schema.Model);
            return await HqOnlineWeightWriter.SaveAsync(db,live,"7779520",_=>
                {var item=Parse(cross);item.MaXuong="1";return Task.FromResult(new HqOnlineWeightWriter.Result(item,false,null));},(_,_)=>Task.FromResult<string?>(null));
        });
        var httpTask=Task.Run(()=>Send((JObject)cross.DeepClone()));
        var online=await onlineTask;var http=await httpTask;
        Check(online.Error==null && Status(http)==200 && schema.Set<HQ_PhieuCan>().Count(x=>x.Id==live.Id)==1,
            "HTTP và online cùng Id dùng chung khóa SQL, chỉ một phiếu");

        var cardRaces=await Task.WhenAll(new[]{sample.TheId,"OTHER_CARD"}.Select(card=>Task.Run(()=>
        {
            var p=Payload("20261022154900");p["TheId"]=card;return Send(p);
        })));
        Check(cardRaces.Count(x=>Status(x)==200)==1 && cardRaces.Count(x=>Status(x)==400)==1 &&
            schema.Set<HQ_PhieuCan>().Count(x=>x.Id=="7779520.20261022154900")==1,
            "Hai thẻ tranh cùng Id: một phiếu, bên xung đột không được HTTP 200");

        object Cache(string property,object items)
        {
            var type=typeof(IMainService).GetProperty(property)!.PropertyType;
            var vm=RuntimeHelpers.GetUninitializedObject(type);
            type.GetField("items",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(vm,items);
            return vm;
        }
        var cardsCache=Cache("VmThe",new ObservableRangeCollection<TheTu>{new(){MaTheTu="ROUTE_CARD",MaNhanVien="ROUTE_GROUP"}});
        var peopleCache=Cache("VmNhanVien",new ObservableRangeCollection<NhanVienDaiThanh>{new(){MaNhanVien="ROUTE_GROUP",IsNhom=true,IsHuman=true,Name="Nhóm test",MaHoSo="ROUTE_GROUP"}});
        var allowCache=true;
        var cachedMain=Proxy<IMainService>((method,_)=>allowCache ? method.Name switch
        {
            "get_VmThe"=>cardsCache,"get_VmNhanVien"=>peopleCache,
            _=>throw new Exception("Không được lookup DAO hoặc tạo VM: "+method.Name)
        }:throw new Exception("Replay không được cần cache"));
        var routeDbOpens=0;
        var route=new TestCommit(machines,cachedMain,()=>{routeDbOpens++;return new TestDb(connection,schema.Model);});
        machine.MaLo="ROUTE_LO";machine.MaSize="20X20";machine.MaThanhPham="PERF";machine.MaLoaiNguyenLieu="DuaLUOI";
        // Online groups now need the same current-day shift/snapshot as employees.
        // Historical HTTP samples above stay unchanged and do not acquire this requirement.
        var routeTime=ScaleWorkshopHistory.BusinessNow().AddMinutes(-2);
        routeTime=routeTime.AddTicks(-(routeTime.Ticks % TimeSpan.TicksPerSecond));
        var checkInTime=routeTime.AddSeconds(-1);
        var rootId=machine.Id+"."+checkInTime.ToString("yyyyMMddHHmmss");
        schema.Add(new CheckInOut {Id=rootId,MaChamCong="ROUTE_CARD",ThoiGian=checkInTime,
            MaSoMay=int.Parse(machine.Id),TenMay="TEST",TrangThai="Vào",MaXuong="1"});
        schema.Add(new ScaleAttendanceScan {Id=rootId,VaoId=rootId,MaSoMay=int.Parse(machine.Id),ThoiGian=checkInTime,
            TrangThai="Vào",MaThanhPham="PERF",MaLoaiNguyenLieu="DuaLUOI",MaXuong="1"});
        schema.SaveChanges();
        var routeRequest=new DataLite {Id=machine.Id+"."+routeTime.ToString("yyyyMMddHHmmss"),
            NgayGio=routeTime.ToString("yyyyMMddHHmmss"),TheId="ROUTE_CARD",TrongLuong=1.4m,Stated="ST"};
        var routeReply=await route.CommitLite(JsonConvert.SerializeObject(routeRequest),new ClientInfo{Id=machine.Id},"LITE");
        var routeData=JsonConvert.DeserializeObject<DataLiteRes>(routeReply.Item2)!;
        Check(routeReply.Item1 && routeData.TongSoRoCan==1 && routeData.TongTrongLuongCan==1.4m && routeDbOpens==2,
            "CommitLite thật: async INSERT + tổng đúng, hai context ghi/đọc, không DAO lookup thừa");
        await HqOnlineUi.WhenIdleAsync(machine).WaitAsync(TimeSpan.FromSeconds(3));
        var addsBeforeReplay=uiAdds;
        allowCache=false;machine.MaLo=null;machine.MaSize=null;machine.MaThanhPham=null;machine.MaLoaiNguyenLieu=null;
        var replayReply=await route.CommitLite(JsonConvert.SerializeObject(routeRequest),new ClientInfo{Id=machine.Id},"LITE");
        await HqOnlineUi.WhenIdleAsync(machine).WaitAsync(TimeSpan.FromSeconds(3));
        Check(replayReply.Item1 && JsonConvert.DeserializeObject<DataLiteRes>(replayReply.Item2)!.TongSoRoCan==1 && uiAdds==addsBeforeReplay,
            "CommitLite retry sau mất cấu hình/cache vẫn xác nhận tổng đúng, không thêm UI/phiếu");

        allowCache = true;
        machine.MaLo = "ROUTE_LO"; machine.MaSize = "20X20";
        machine.MaThanhPham = "PERF"; machine.MaLoaiNguyenLieu = "DuaLUOI";
        async Task VerifyCommitFailureAsync(int seconds, string fault, string expected, int rows, int newUi)
        {
            var stamp = routeTime.AddSeconds(seconds).ToString("yyyyMMddHHmmss");
            var request = new DataLite { Id = machine.Id + "." + stamp, NgayGio = stamp, TheId = "ROUTE_CARD", TrongLuong = 1.4m, Stated = "ST" };
            var calls = 0;
            var unreachable = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connection)
            {
                DataSource = @"(localdb)\RCQ_NoSuchInstance_" + Guid.NewGuid().ToString("N"),
                ConnectTimeout = 2, ConnectRetryCount = 0
            }.ConnectionString;
            var routeWithFault = new TestCommit(machines, cachedMain, () =>
            {
                calls++;
                if (fault == "unavailable") return new TestDb(unreachable, schema.Model);
                IInterceptor[] interceptors = calls == 1 ? fault switch
                {
                    "before" => [new CommitFault(false)],
                    "after" => [new CommitFault(true)],
                    _ => [new ConnectionFault()]
                } : [];
                return new TestDb(connection, schema.Model, interceptors);
            });
            await using var locker = new TestDb(connection, schema.Model);
            await using var heldLock = fault == "blocked" ? await locker.Database.BeginTransactionAsync() : null;
            if (heldLock != null)
            {
                var resource = "HQWeightBackup:" + request.Id;
                await locker.Database.ExecuteSqlInterpolatedAsync($@"EXEC sys.sp_getapplock
                    @Resource={resource}, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=1000;");
            }
            var beforeUi = uiAdds;
            var started = System.Diagnostics.Stopwatch.StartNew();
            var reply = await routeWithFault.CommitLite(JsonConvert.SerializeObject(request), new ClientInfo { Id = machine.Id }, "LITE");
            await HqOnlineUi.WhenIdleAsync(machine).WaitAsync(TimeSpan.FromSeconds(3));
            Check((string?)JObject.Parse(reply.Item2)["SaveStatus"] == expected &&
                await schema.Set<HQ_PhieuCan>().CountAsync(x => x.Id == request.Id) == rows &&
                uiAdds - beforeUi == newUi && calls >= 2 && started.Elapsed < TimeSpan.FromSeconds(11),
                "Xác minh COMMIT " + fault + " → " + expected + ", đúng số dòng và cập nhật UI");
        }
        await VerifyCommitFailureAsync(1, "after", "SAVED", 1, 1);
        await VerifyCommitFailureAsync(2, "before", "NOT_SAVED", 0, 0);
        await VerifyCommitFailureAsync(3, "blocked", "UNKNOWN", 0, 0);
        await VerifyCommitFailureAsync(4, "unavailable", "UNKNOWN", 0, 0);

        schema.Add(new MayCan { Id = "7779520", DisplayName = "CSV TEST", WKv = AppKV.Hq, MaXuong = "1",
            SCode = "", Par1 = "", Par2 = "", Par3 = "", Par4 = "" });
        schema.Add(new HQ_LoaiNguyenLieu { Id = "MANUAL-NL", Ten = "Nguyên liệu test", SuDung = true });
        schema.SaveChanges();
        ScaleReportSync.Report CsvAt(string time)
        {
            var row = (JObject)legacyReport.Rows[0].DeepClone();
            row["Id"] = "7779520." + time;
            row["NgayGio"] = time;
            row["Ngay"] = time[..8];
            return legacyReport with { Day = DateOnly.ParseExact(time[..8], "yyyyMMdd"), Rows = new JArray(row) };
        }
        using (var importDb = new TestDb(connection, schema.Model))
        {
            var downloaded = CsvAt("20261022154058");
            var report = ScaleReportSync.ReadSnapshotCsv(downloaded, ScaleReportSync.CreateSnapshotCsv(downloaded));
            var counts = await ScaleReportCsvMerge.RunAsync(importDb, report, "1", "", save: true);
            Check(counts.Added == 1 && counts.Nearest == 1 &&
                schema.Set<HQ_PhieuCan>().AsNoTracking().Single(x => x.Id == "7779520.20261022154058").MaLoaiNguyenLieu == "DuaLUOI",
                "CSV bổ sung Id thiếu bằng nguyên liệu của phiếu SQL gần nhất");
            await CheckSyncNotice(report, counts, "22/10/2026: Đủ 1/1 phiếu (thêm 1)");
            var again = await ScaleReportCsvMerge.RunAsync(importDb, report, "1", "", save: true);
            Check(again.Added == 0 && again.Existing == 1, "Nạp lại CSV không ghi đè hoặc ghi trùng");
            await CheckSyncNotice(report, again, "22/10/2026: Đủ 1/1 phiếu (thêm 0)");
            var noReference = CsvAt("20261021102001");
            var preview = await ScaleReportCsvMerge.RunAsync(importDb, noReference, "1", "", save: false);
            Check(preview.Unresolved == 1 && !schema.Set<HQ_PhieuCan>().Any(x => x.Id == "7779520.20261021102001"),
                "Không có phiếu cùng ngày phải chọn thủ công và xem trước không ghi SQL");
            var chosen = await ScaleReportCsvMerge.RunAsync(importDb, noReference, "1", "MANUAL-NL", save: true);
            Check(chosen.Manual == 1 && schema.Set<HQ_PhieuCan>().AsNoTracking()
                .Single(x => x.Id == "7779520.20261021102001").MaLoaiNguyenLieu == "MANUAL-NL",
                "Phiếu không có tham chiếu dùng nguyên liệu người vận hành chọn");
            var otherDayComplete = await ScaleReportCsvMerge.RunAsync(importDb, noReference, "1", "", save: false);
            await CheckSyncNotice(noReference, otherDayComplete, "21/10/2026: Đủ 1/1 phiếu (thêm 0)");
        }
        var previousId = "7779520.20261022154058";
        await schema.Set<HQ_PhieuCan>().Where(x => x.Id == previousId).ExecuteUpdateAsync(set => set
            .SetProperty(x => x.TrongLuong, 9.750m).SetProperty(x => x.TrongLuongTare, .710m)
            .SetProperty(x => x.GhiChu, "Giữ ghi chú SQL"));
        var changedReport = CsvAt("20261022154058") with { Net = 9.760m };
        changedReport.Rows[0]!["TrongLuongNhan"] = "9.760";
        changedReport.Rows[0]!["TrongLuongTare"] = "0.710";
        var oldDayCount = await schema.Set<HQ_PhieuCan>().CountAsync(x => x.MayCan == "7779520" && x.Ngay == changedReport.Day);
        var sqlOnlyId = "7779520.20261022154059";
        var sqlOnlyBefore = JObject.FromObject(await schema.Set<HQ_PhieuCan>().AsNoTracking().SingleAsync(x => x.Id == sqlOnlyId));
        using (var correctionDb = new TestDb(connection, schema.Model))
        {
            try
            {
                await ScaleReportCsvMerge.RunAsync(correctionDb, changedReport, "1", "", save:true);
                Check(false, "Nạp CSV thường không được tự ghi đè");
            }
            catch (ArgumentException ex)
            {
                Check(ex.Message.Contains("Không ghi đè"), "Nạp CSV thường vẫn chặn ghi đè");
            }
            var preview = await ScaleReportCsvMerge.RunAsync(correctionDb, changedReport, "1", "", save:false, correctFromScale:true);
            Check(preview.Added == 0 && preview.Corrections.Single().Before.Net == 9.750m &&
                preview.Corrections.Single().After.Net == 9.760m &&
                await schema.Set<HQ_PhieuCan>().AsNoTracking().AnyAsync(x => x.Id == previousId && x.TrongLuong == 9.750m),
                "Kiểm tra trước khi đồng bộ nhận đúng chênh lệch 9.750 → 9.760 và chưa sửa SQL");
            var corrected = await ScaleReportCsvMerge.RunAsync(correctionDb, changedReport, "1", "", save:true, correctFromScale:true);
            var updated = await schema.Set<HQ_PhieuCan>().AsNoTracking().SingleAsync(x => x.Id == previousId);
            Check(corrected.Added == 0 && corrected.Corrections.Count == 1 && updated.TrongLuong == 9.760m &&
                updated.TrongLuongTare == .710m && updated.MaLoaiNguyenLieu == "DuaLUOI" &&
                updated.GhiChu == "Giữ ghi chú SQL" && updated.MaXuong == "1" &&
                await schema.Set<HQ_PhieuCan>().CountAsync(x => x.MayCan == "7779520" && x.Ngay == changedReport.Day) == oldDayCount,
                "Sync tự cập nhật đúng Id theo cân, giữ mã nguyên liệu cũ khi báo cáo thiếu, không xóa phiếu SQL");
            var sqlOnlyAfter = JObject.FromObject(await schema.Set<HQ_PhieuCan>().AsNoTracking().SingleAsync(x => x.Id == sqlOnlyId));
            Check(JToken.DeepEquals(sqlOnlyBefore, sqlOnlyAfter), "Phiếu chỉ có trên SQL cùng cân/ngày được giữ nguyên toàn bộ sau Sync");
            await CheckSyncNotice(changedReport, corrected, "22/10/2026: Đủ 1/1 phiếu (thêm 0, cập nhật 1)");
            var repeated = await ScaleReportCsvMerge.RunAsync(correctionDb, changedReport, "1", "", save:true, correctFromScale:true);
            Check(repeated.Added == 0 && repeated.Existing == 1 && repeated.Corrections.Count == 0, "Sync lại không cập nhật phiếu đã khớp");
            var wrongTime = changedReport with { Rows = (JArray)changedReport.Rows.DeepClone() };
            wrongTime.Rows[0]!["NgayGio"] = "20261022154057";
            try
            {
                await ScaleReportCsvMerge.RunAsync(correctionDb, wrongTime, "1", "", save:true, correctFromScale:true);
                Check(false, "Không được đổi giờ của Id đã lưu");
            }
            catch (ArgumentException ex)
            {
                Check(ex.Message.Contains("khác giờ cân"), "Không ghi đè khi Id cũ có giờ cân khác");
            }
        }
        schema.Database.ExecuteSqlRaw("DELETE dbo.LichSuXuongMayCan");
        Check(Status(Send(Payload()))==200,"Retry đã lưu không phụ thuộc cấu hình/lịch sử hiện tại bị thay đổi");
        Check(Status(Send(Payload("20261022155000")))==400,"Phiếu mới vẫn cần xưởng lịch sử, không bỏ kiểm tra theo retry");

        var offlineMachines = Enumerable.Range(0, 12).Select(i => new MayCan
        {
            Id = (97000000 + i).ToString(), DisplayName = "HTTP LOAD", WKv = AppKV.Hq, MaXuong = "1"
        }).ToDictionary(x => x.Id);
        schema.AddRange(offlineMachines.Keys.Select(id => new LichSuXuongMayCan
            { MayCan = id, MaXuong = "1", TuThoiGian = new DateTime(2026, 10, 1) }));
        await schema.SaveChangesAsync();
        var offlineProxy = Proxy<IMayCansService>((m, a) => m.Name switch
        {
            "Find" => offlineMachines.GetValueOrDefault((string)a![0]!),
            "CommandSetNhanVien" => Task.FromResult(true),
            "AddItem" or "NotifyItemChanged" => null,
            _ => throw new Exception("Unexpected service: " + m.Name)
        });
        var offlineTimer = System.Diagnostics.Stopwatch.StartNew();
        var ackMs = new List<double>();
        for (var round = 0; round < 10; round++)
        {
            var at = new DateTime(2026, 10, 22, 16, 0, 0).AddMinutes(round);
            var timestamp = at.ToString("yyyyMMddHHmmss");
            var batch = offlineMachines.Keys.Select((id, i) => (Id: id, Card: (2000000000L + i).ToString())).ToArray();
            var replies = await Task.WhenAll(batch.Select(device => Task.Run(() =>
            {
                var payload = Payload(timestamp);
                payload["Id"] = device.Id + "." + timestamp;
                payload["MayCan"] = device.Id;
                payload["TheId"] = device.Card;
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                var result = new TestController(offlineProxy, main, () => new TestDb(connection, schema.Model)).PostSilent(payload);
                return (Result: result, AckMs: System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            })));
            ackMs.AddRange(replies.Select(x => x.AckMs));
            Check(replies.All(x => Status(x.Result) == 200 && (bool?)Body(x.Result)["duplicated"] == false),
                $"Offline HTTP đợt {round + 1}: cả 12 cân lưu thành công");
            var ids = batch.Select(x => x.Id + "." + timestamp).ToArray();
            var persisted = await schema.Set<HQ_PhieuCan>().AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync();
            Check(persisted.Count == batch.Length && batch.All(device => persisted.Any(x => x.Id == device.Id + "." + timestamp &&
                x.MayCan == device.Id && x.NgayGio == at && x.MaXuong == "1" && x.TrongLuong == 1.4m &&
                x.TrongLuongTare == 0m && x.MaLoaiNguyenLieu == "DuaLUOI" && x.MaNhanVien == "0030" && x.TheId == device.Card)),
                $"Offline SQL đợt {round + 1}: đối chiếu đúng 12 phiếu");
        }
        Console.WriteLine($"LOAD HTTP: 120 phiếu, 12 cân mỗi đợt, {offlineTimer.Elapsed.TotalSeconds:F2}s gồm truy vấn xác minh.");
        ackMs.Sort();
        Console.WriteLine($"HTTP ACK LOCALDB: p50={ackMs[(int)Math.Ceiling(ackMs.Count*.50)-1]:F2}ms p95={ackMs[(int)Math.Ceiling(ackMs.Count*.95)-1]:F2}ms max={ackMs[^1]:F2}ms; controller→SQL commit→action response, exclude IIS/network.");

        var webBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        webBuilder.Logging.ClearProviders();
        webBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var web = webBuilder.Build();
        web.MapPost("/backup-test", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var payload = await reader.ReadToEndAsync(ctx.RequestAborted);
            var reply = new TestController(offlineProxy, main, () => new TestDb(connection, schema.Model)).PostSilent(payload);
            return Results.Text(Body(reply).ToString(Formatting.None), "application/json", statusCode: Status(reply));
        });
        await web.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(web.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        var sentAt = "20261022170000";
        var measurements = await Task.WhenAll(offlineMachines.Keys.Select(async (id, i) =>
        {
            var payload = Payload(sentAt);
            var ticketId = id + "." + sentAt;
            payload["Id"] = ticketId;
            payload["MayCan"] = id;
            payload["TheId"] = (2000000000L + i).ToString();
            using var content = new StringContent(payload.ToString(Formatting.None), System.Text.Encoding.UTF8, "application/json");
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            using var response = await client.PostAsync("/backup-test", content);
            var body = JObject.Parse(await response.Content.ReadAsStringAsync());
            return (Id: ticketId, Valid: response.IsSuccessStatusCode && (string?)body["Id"] == ticketId &&
                (bool?)body["duplicated"] == false, Ms: System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }));
        var networkIds = measurements.Select(x => x.Id).ToArray();
        Check(measurements.All(x => x.Valid) && await schema.Set<HQ_PhieuCan>().CountAsync(x => networkIds.Contains(x.Id)) == 12,
            "12 cân nhận phản hồi HTTP qua localhost, tất cả Id đã được SQL ghi");
        Console.WriteLine($"HTTP ACK LOOPBACK: 12/12, fastest={measurements.Min(x=>x.Ms):F2}ms slowest={measurements.Max(x=>x.Ms):F2}ms (cold HTTP route, not IIS).");
        await web.StopAsync();

        // These two legacy endpoints create their own contexts. Pin the connection to the
        // same disposable LocalDB fixture for this block; never load deploy settings.
        var previousConnection = AppViewModels.Base.Ins.ConnectionString2;
        try
        {
            AppViewModels.Base.Ins.ConnectionString2 = connection;
            var vmLo = (ViewModels.Repos.HQ.HQ_LoViewModel)RuntimeHelpers.GetUninitializedObject(typeof(ViewModels.Repos.HQ.HQ_LoViewModel));
            var vmApp = (AppViewModels.AppViewModel)RuntimeHelpers.GetUninitializedObject(typeof(AppViewModels.AppViewModel));
            vmApp.LoKv = AppKV.Hq;
            var lotMain = Proxy<IMainService>((method, _) => method.Name switch
            {
                "get_VmLoHq" => vmLo, "get_VmApp" => vmApp, _ => throw new Exception(method.Name)
            });
            var lotController = new LoController(lotMain, machines);
            var at = new DateTime(2000, 1, 1, 3, 0, 0);
            schema.AddRange(
                new HQ_Lo { Id = "TEST-LOT", MNgay = at },
                new HQ_Lo { Id = "OLD-LOT", MNgay = at.AddDays(-1) },
                new HQ_Lo_D { LoId = "TEST-LOT", MNgay = at },
                new HQ_Lo_U { LoId = "TEST-LOT", MNgay = at });
            await schema.SaveChangesAsync();
            foreach (var action in new Func<string, int, int, IActionResult>[] { lotController.Gets, lotController.GetDs, lotController.GetUs })
            {
                foreach (var input in new[] { "20000101", "20000101000000", "machine=7779520,20000101000000", "machine=7779520,20000101235959" })
                {
                    var response = action(input, 1, 10);
                    // Materialize the response so the mapping (not just status) is checked.
                    Check(response is OkObjectResult ok && JObject.FromObject(ok.Value!).SelectToken("data[0].Id")?.Value<string>() == "TEST-LOT" &&
                        JObject.FromObject(ok.Value!).Value<int>("total") == 1, "Tải lô giữ bộ lọc ngày: " + action.Method.Name + " " + input);
                }
                Check(action("machine=7779520,20000230000000", 1, 10) is BadRequestObjectResult &&
                    action("20000101240000", 1, 10) is BadRequestObjectResult,
                    "Ngày hoặc giờ không hợp lệ trả HTTP 400: " + action.Method.Name);
                Check(action("machine=UNKNOWN,20000101000000", 1, 10) is NotFoundObjectResult,
                    "Cân không tồn tại vẫn trả HTTP 404: " + action.Method.Name);
            }
            checks += await WorkshopAttendanceChecks.RunAsync(schema);
            checks += await WorkshopDeviceRegistryChecks.RunAsync(schema, () => new TestDb(connection, schema.Model));
        }
        finally { AppViewModels.Base.Ins.ConnectionString2 = previousConnection; }
    }
    finally { schema.Database.EnsureDeleted(); }
    checks += await BackupScanChecks.RunAsync();
    checks += await TicketJournalChecks.RunAsync();
}
Console.WriteLine($"PASS: {checks} HTTP backup checks; "+(args.Contains("--sql-localdb")?"SQL LocalDB riêng, không SQL xưởng.":"parse-only, không SQL."));

static T Proxy<T>(Func<MethodInfo,object?[]?,object?> handler) where T:class
{
    var p=DispatchProxy.Create<T,MockService>();((MockService)(object)p).Handler=handler;return p;
}
public class MockService:DispatchProxy
{
    public Func<MethodInfo,object?[]?,object?> Handler=null!;
    protected override object? Invoke(MethodInfo? m,object?[]? a)=>Handler(m!,a);
}
sealed class TestController(IMayCansService machines,IMainService main,Func<dbPMScontext> factory):DataController(machines,main)
{
    protected override dbPMScontext CreateHqBackupDb()=>factory();
}
sealed class SchemaDb(string connection):DbContext
{
    protected override void OnConfiguring(DbContextOptionsBuilder b)=>b.UseSqlServer(connection);
    protected override void OnModelCreating(ModelBuilder m)
    {
        m.Entity<HQ_PhieuCan>(); m.Entity<LichSuXuongMayCan>(); m.Entity<CheckInOut>();
        m.Entity<ScaleAttendanceScan>(); m.Entity<MayCan>(); m.Entity<HQ_LoaiNguyenLieu>();
        m.Entity<HQ_Lo>(); m.Entity<HQ_Lo_D>(); m.Entity<HQ_Lo_U>();
        m.Entity<TheTu>(); m.Entity<NhanVienDaiThanh>(); m.Entity<WorkshopAttendance>();
        m.Entity<WorkshopDevice>(); m.Entity<XiNghiep>(); m.Entity<NguoiDung>();
    }
}
sealed class TestCommit(IMayCansService machines,IMainService main,Func<dbPMScontext> factory)
    :CommitService(machines,null!,main,Options.Create(new ScaleAttendanceOptions()))
{
    protected override dbPMScontext CreateHqOnlineDb()=>factory();
}
sealed class TestDb(string connection,IModel model, params IInterceptor[] interceptors):dbPMScontext(
    new DbContextOptionsBuilder<dbPMScontext>().UseSqlServer(connection).UseModel(model).AddInterceptors(interceptors).Options)
{
    protected override void OnConfiguring(DbContextOptionsBuilder b) { }
}
sealed class CommitFault(bool after) : DbTransactionInterceptor
{
    public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
        after ? ValueTask.FromResult(result) : throw new OperationCanceledException("test: before commit");

    public override Task TransactionCommittedAsync(DbTransaction transaction,
        TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
        after ? throw new OperationCanceledException("test: after commit") : Task.CompletedTask;
}
sealed class ConnectionFault : DbConnectionInterceptor
{
    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
        ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
        throw new OperationCanceledException("test: cannot open SQL connection");
}
