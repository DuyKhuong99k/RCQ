using System.Data.Common;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Models.Repos;
using Models.Repos.Models;
using MvvmHelpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Services;
using Vars;
using Vars.Hubs;
using ViewModels.Repos.Hubs.IServices;

/// <summary>Ticket journal and recheck, on its own LocalDB and its own temp folder. Never the real App_Data.</summary>
internal static class TicketJournalChecks
{
    private const string Card = "JOURNAL_CARD";
    private static readonly HqTicketJournal Journal = HqTicketJournal.Shared;

    public static async Task<int> RunAsync()
    {
        var checks = 0;
        void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("FAIL: " + name);
            checks++;
            Console.WriteLine("PASS: " + name);
        }

        var root = Path.Combine(Path.GetTempPath(), "RCQ_Journal_" + Guid.NewGuid().ToString("N"));
        var connection = @"Server=(localdb)\MSSQLLocalDB;Database=RCQ_JournalTest_" + Guid.NewGuid().ToString("N") +
            ";Integrated Security=True;TrustServerCertificate=True";
        using var schema = new SchemaDb(connection);
        var previousConnection = AppViewModels.Base.Ins.ConnectionString2;
        try
        {
            schema.Database.EnsureCreated();
            var fixture = new Fixture(connection, schema);
            fixture.Seed();
            string Folder(string name) => Path.Combine(root, name);

            // Journal off: no file, tickets as before.
            var off = await fixture.SendAsync(1, 1);
            Check(Status(off) == "SAVED" && Journal.Directory == null && !Directory.Exists(root),
                "Chưa Start thì không ghi file nào, phiếu vẫn lưu");

            // Normal, resend, rejected.
            Journal.Start(Folder("online"));
            var saved = await fixture.SendAsync(1, 2);
            var replay = await fixture.SendAsync(1, 2);
            var rejected = await fixture.SendAsync(1, 3, card: "UNKNOWN_CARD");
            var unstable = await fixture.SendAsync(1, 4, state: "US");
            await Journal.StopAsync();
            var lines = Read(Folder("online"));
            Check(Status(saved) == "SAVED" && Status(replay) == "SAVED" && Status(rejected) == "NOT_SAVED" && Status(unstable) == "NOT_SAVED",
                "Có nhật ký: kết quả trả cho cân không đổi");
            Check(lines.Select(x => x.Event).SequenceEqual(new[] { "RX", "RESULT", "RX", "RESULT", "RX", "RESULT" }),
                "Mỗi phiếu ổn định có RX rồi RESULT; US không ghi");
            Check(lines[0] is { Machine: "98000001", Card: Card, Kg: 1.4m, Tare: .71m, Lot: "J_LO", Size: "20X20", Product: "PERF", Material: "DuaLUOI", Source: "ONLINE" } &&
                lines[0].Id == fixture.Id(1, 2) && lines[1].SaveStatus == "SAVED" && lines[1].Reason == null &&
                lines[3].Reason == "ALREADY_SAVED" && lines[5].SaveStatus == "NOT_SAVED" && !string.IsNullOrEmpty(lines[5].Reason),
                "Dòng nhật ký đủ máy, Id, thẻ, kg, bì, lô, size, thành phẩm, nguyên liệu, trạng thái, lý do");
            var today = HqTicketJournal.BusinessDay(DateTime.UtcNow);
            Check(File.Exists(HqTicketJournal.FilePath(Folder("online"), today)) &&
                HqTicketJournal.BusinessDay(new DateTime(2026, 12, 26, 16, 59, 59)) == new DateOnly(2026, 12, 26) &&
                HqTicketJournal.BusinessDay(new DateTime(2026, 12, 26, 17, 0, 0)) == new DateOnly(2026, 12, 27),
                "Tên file theo ngày UTC+7");

            // SQL completely down: every ticket still has RX; when SQL is back the recheck settles them.
            var down = Folder("sql-down");
            Journal.Start(down);
            var outage = await Task.WhenAll(Enumerable.Range(1, 5).Select(m => fixture.SendAsync(m, 10, db: fixture.Unreachable)));
            await Journal.StopAsync();
            lines = Read(down);
            Check(outage.All(x => Status(x) == "UNKNOWN") && lines.Count(x => x.Event == "RX") == 5 &&
                lines.Where(x => x.Event == "RX").Select(x => x.Id).Distinct().Count() == 5 &&
                lines.Count(x => x.Event == "RESULT" && x.SaveStatus == "UNKNOWN") == 5,
                "SQL tắt, cân 5 phiếu: đủ 5 dòng RX, trả UNKNOWN như cũ");
            Journal.Start(down);
            var recheck = new Recheck(fixture.Db);
            var stillDown = new Recheck(fixture.Unreachable);
            var failedRecheck = false;
            try { await stillDown.RunOnceAsync(CancellationToken.None); } catch (Exception ex) when (ex is DbException) { failedRecheck = true; }
            Check(failedRecheck && Read(down).All(x => x.Event != "RECHECK"), "SQL chưa lên: không ghi RECHECK đoán mò, để lần sau");
            await recheck.RunOnceAsync(CancellationToken.None);
            await recheck.RunOnceAsync(CancellationToken.None);
            Check(Read(down).Count(x => x.Event == "RECHECK" && x.SaveStatus == "ABSENT") == 5 &&
                await fixture.CountAsync(10) == 0, "SQL có lại: 5 RECHECK ABSENT, chạy lại không lặp, không tự INSERT");
            await Journal.StopAsync();

            // Process killed around COMMIT. A torn last line must not hide the next one.
            foreach (var (kind, second, expected, rows) in new[] { ("before", 20, "ABSENT", 0), ("after", 21, "SAVED", 1) })
            {
                var folder = Folder("kill-" + kind);
                await KillChildAsync(kind, folder, connection, fixture.Base, second);
                Check(Read(folder).Single() is { Event: "RX" } rx && rx.Id == fixture.Id(1, second),
                    $"Tắt ngang tiến trình ({kind} COMMIT): RX đã nằm trên đĩa");
                await File.AppendAllTextAsync(HqTicketJournal.FilePath(folder, today), "{\"utc\":\"2026-12-");
                Journal.Start(folder);
                var early = new Recheck(fixture.Db, TimeSpan.Zero);
                await early.RunOnceAsync(CancellationToken.None);
                Check(Read(folder).All(x => x.Event != "RECHECK"), "RX dưới 2 phút chưa bị kết luận");
                await new Recheck(fixture.Db).RunOnceAsync(CancellationToken.None);
                await Journal.StopAsync();
                var marks = Read(folder).Where(x => x.Event == "RECHECK").ToArray();
                Check(marks.Length == 1 && marks[0].SaveStatus == expected && await fixture.CountAsync(second) == rows,
                    $"Mở lại Hub: RECHECK {expected}, dòng cuối bị cắt không làm hỏng dòng sau");
            }

            // Suspected duplicate through the real ChatHub delivery.
            var suspects = Folder("suspect");
            Journal.Start(suspects);
            Check(await fixture.HubSendAsync(1, 30, sent: false), "Mất kết nối khi trả lời: Hub ngắt kết nối cũ như trước");
            await fixture.HubSendAsync(1, 31, sent: true);
            await fixture.HubSendAsync(1, 32, sent: true, weight: 1.5m);
            await fixture.HubSendAsync(2, 33, sent: true);
            await fixture.HubSendAsync(2, 34, sent: true);
            var marker = new Recheck(fixture.Db);
            await marker.RunOnceAsync(CancellationToken.None);
            await marker.RunOnceAsync(CancellationToken.None);
            await new Recheck(fixture.Db).RunOnceAsync(CancellationToken.None); // like a restart
            await Journal.StopAsync();
            lines = Read(suspects);
            var suspect = lines.Where(x => x.Event == "SUSPECT_DUP").ToArray();
            Check(lines.Count(x => x.Event == "REPLY" && x.Reason == "SENT") == 4 &&
                lines.Single(x => x.Event == "REPLY" && x.Reason == "UNCONFIRMED") is { SaveStatus: "SAVED" } lost && lost.Id == fixture.Id(1, 30),
                "REPLY ghi đúng SENT/UNCONFIRMED kèm trạng thái đã lưu");
            Check(suspect.Length == 1 && suspect[0].Id == fixture.Id(1, 30) && suspect[0].OtherId == fixture.Id(1, 31),
                "Chỉ cặp cùng máy/thẻ/kg/bì sau UNCONFIRMED bị đánh dấu, đúng một lần kể cả sau khởi động lại");
            Check(await fixture.CountAsync(30, 31, 32, 33, 34) == 5, "Nghi trùng chỉ đánh dấu: cả hai phiếu vẫn còn trong SQL");

            // Backup before workshop history, HTTP and WSS.
            var rejects = Folder("reject");
            Journal.Start(rejects);
            var payload = fixture.Backup("20260930100000");
            for (var i = 0; i < 3; i++)
            {
                var result = (ObjectResult)(i % 2 == 0 ? fixture.Controller().Post(payload) : fixture.Controller().PostSilent(payload));
                Check(result.StatusCode == 400, "Phiếu trước mốc lịch sử xưởng vẫn HTTP 400, lần " + (i + 1));
            }
            await Journal.StopAsync();
            Journal.Start(rejects); // same day after a restart
            fixture.Controller().Post(payload);
            await Journal.StopAsync();
            lines = Read(rejects);
            Check(lines.Count == 1 && lines[0] is { Event: "REJECT", Source: "HTTP_BACKUP", SaveStatus: "NOT_SAVED" } &&
                lines[0].Id == (string)payload["Id"]! && JToken.DeepEquals(JObject.Parse(lines[0].Json!), payload) &&
                !await schema.Set<HQ_PhieuCan>().AnyAsync(x => x.Id == lines[0].Id),
                "Gửi lại nhiều lần, kể cả sau khởi động lại: 1 REJECT có lý do và JSON gốc, 0 phiếu");
            schema.Add(new LichSuXuongMayCan { MayCan = "98000001", MaXuong = "1", TuThoiGian = new DateTime(2026, 9, 1) });
            await schema.SaveChangesAsync();
            Check(((ObjectResult)fixture.Controller().Post(payload)).StatusCode == 200 &&
                ((ObjectResult)fixture.Controller().Post(payload)).StatusCode == 200 &&
                await schema.Set<HQ_PhieuCan>().CountAsync(x => x.Id == lines[0].Id) == 1,
                "Bổ sung lịch sử xưởng rồi gửi lại cùng Id: lưu đúng 1 phiếu");

            AppViewModels.Base.Ins.ConnectionString2 = connection;
            Journal.Start(Folder("wss"));
            var good = fixture.Wss("20261022100000");
            var bad = fixture.Wss("20260801100000");
            for (var i = 0; i < 2; i++)
                Check(!HqWeightBackupProcessor.Process(new[] { good, bad }, new ClientInfo { Id = "98000001" }, "PHIEUCANADDS", 16, true, attendanceEnabled: false).Item1,
                    "Đợt WSS có phiếu lỗi vẫn báo lỗi cả đợt như cũ");
            var big = fixture.Wss("20260802100000");
            big.MaLo = new string('ệ', 9000);
            HqWeightBackupProcessor.Process(new[] { big }, new ClientInfo { Id = "98000001" }, "PHIEUCANADD", 16, false, attendanceEnabled: false);
            await Journal.StopAsync();
            lines = Read(Folder("wss"));
            Check(lines.Count == 2 && lines.All(x => x is { Event: "REJECT", Source: "WSS_BACKUP" }) && lines[0].Id == bad.Id,
                "WSS: 1 REJECT cho đúng phiếu lỗi trong đợt, không lặp khi gửi lại");
            Check(System.Text.Encoding.UTF8.GetByteCount(lines[1].Json!) is <= 8192 and > 8100 && !lines[1].Json!.Contains('\uFFFD'),
                "JSON gốc cắt ở 8KB, không cắt giữa ký tự tiếng Việt");

            // Broken disks must cost nothing but the journal line.
            var fileInTheWay = Folder("not-a-folder");
            await File.WriteAllTextAsync(fileInTheWay, "x");
            var droppedBefore = Journal.Dropped;
            Journal.Start(fileInTheWay);
            var noFolder = await fixture.SendAsync(1, 40);
            await Journal.StopAsync();
            Check(Status(noFolder) == "SAVED" && await fixture.CountAsync(40) == 1 && Journal.Dropped > droppedBefore,
                "Thư mục không ghi được: phiếu vẫn lưu, số dòng mất được đếm");

            var readOnly = Folder("read-only");
            Directory.CreateDirectory(readOnly);
            var readOnlyFile = HqTicketJournal.FilePath(readOnly, today);
            await File.WriteAllTextAsync(readOnlyFile, "");
            File.SetAttributes(readOnlyFile, FileAttributes.ReadOnly);
            Journal.Start(readOnly);
            var denied = await fixture.SendAsync(1, 41);
            await Journal.StopAsync();
            File.SetAttributes(readOnlyFile, FileAttributes.Normal);
            Check(Status(denied) == "SAVED" && await fixture.CountAsync(41) == 1, "File chỉ đọc (từ chối quyền ghi): phiếu vẫn lưu");

            Journal.Start(Folder("full"), _ => new FaultyStream(() => throw new IOException("There is not enough space on the disk.")));
            var full = await fixture.SendAsync(1, 42);
            await Journal.StopAsync();
            Check(Status(full) == "SAVED" && await fixture.CountAsync(42) == 1, "Đĩa đầy: phiếu vẫn lưu");

            using (var release = new ManualResetEventSlim(false))
            {
                Journal.Start(Folder("hung"), _ => new FaultyStream(() => release.Wait()));
                try
                {
                    var watch = Stopwatch.StartNew();
                    var slow = await fixture.SendAsync(1, 43);
                    var firstMs = watch.ElapsedMilliseconds;
                    watch.Restart();
                    var next = await fixture.SendAsync(1, 44);
                    var nextMs = watch.ElapsedMilliseconds;
                    Check(Status(slow) == "SAVED" && Status(next) == "SAVED" && await fixture.CountAsync(43, 44) == 2 &&
                        firstMs is >= 190 and < 1000 && nextMs < 190,
                        $"Đĩa treo: phiếu đầu chờ tối đa 200ms ({firstMs}ms), phiếu sau không chờ ({nextMs}ms), cả hai đã lưu");
                    droppedBefore = Journal.Dropped;
                    for (var i = 0; i < HqTicketJournal.Capacity + 100; i++)
                        Journal.Append(new HqTicketJournalEntry { Utc = DateTime.UtcNow, Event = "TEST" });
                    Check(Journal.Dropped - droppedBefore is >= 90 and <= 110, "Hàng đợi có giới hạn: dòng vượt bị bỏ và được đếm");
                }
                finally { release.Set(); }
                await Journal.StopAsync();
            }

            // Retention removes only expired yyyyMMdd.jsonl files of this folder.
            var old = Folder("retention");
            Directory.CreateDirectory(Path.Combine(old, "sub"));
            string Dated(int days) => today.AddDays(-days).ToString("yyyyMMdd") + ".jsonl";
            foreach (var name in new[] { Dated(31), Dated(30), "notes.jsonl", today.AddDays(-90).ToString("yyyyMMdd") + ".txt", Path.Combine("sub", Dated(90)) })
                await File.WriteAllTextAsync(Path.Combine(old, name), "");
            Journal.Start(old);
            await fixture.SendAsync(1, 50);
            await Journal.StopAsync();
            Check(!File.Exists(Path.Combine(old, Dated(31))) && Directory.GetFiles(old, "*", SearchOption.AllDirectories).Length == 5,
                "Chỉ xóa file yyyyMMdd.jsonl quá 30 ngày, giữ file khác và thư mục con");
        }
        finally
        {
            AppViewModels.Base.Ins.ConnectionString2 = previousConnection;
            await Journal.StopAsync();
            schema.Database.EnsureDeleted();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        return checks;
    }

    /// <summary>Child process: sends one ticket and stops around COMMIT until the parent kills it.</summary>
    public static async Task RunChildAsync(string[] args)
    {
        var (kind, folder, connection, time, second) = (args[1], args[2], args[3], new DateTime(long.Parse(args[4])), int.Parse(args[5]));
        using var schema = new SchemaDb(connection);
        var fixture = new Fixture(connection, schema, time);
        Journal.Start(folder);
        await fixture.SendAsync(1, second, db: () => new TestDb(connection, schema.Model, new HoldCommit(kind == "after")));
    }

    private static async Task KillChildAsync(string kind, string folder, string connection, DateTime time, int second)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var arg in new[] { "--journal-child", kind, folder, connection, time.Ticks.ToString(), second.ToString() }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            while (await child.StandardOutput.ReadLineAsync(limit.Token) is { } line)
                if (line == "HOLDING") return;
            throw new Exception("Child ended before COMMIT was reached");
        }
        finally { child.Kill(); await child.WaitForExitAsync(); }
    }

    private static string? Status(Tuple<bool, string> reply) => (string?)JObject.Parse(reply.Item2)["SaveStatus"];

    private static List<HqTicketJournalEntry> Read(string folder)
    {
        var result = new List<HqTicketJournalEntry>();
        foreach (var path in Directory.GetFiles(folder, "*.jsonl").Order())
        {
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            while (reader.ReadLine() is { } line) if (HqTicketJournal.Parse(line) is { } entry) result.Add(entry);
        }
        return result;
    }

    private sealed class Recheck(Func<dbPMScontext> db, TimeSpan? ahead = null)
        : HqTicketRecheckService(HqTicketJournal.Shared, NullLogger<HqTicketRecheckService>.Instance)
    {
        protected override dbPMScontext CreateDb() => db();
        protected override DateTime UtcNow => DateTime.UtcNow + (ahead ?? TimeSpan.FromMinutes(3));
    }

    private sealed class Fixture
    {
        private readonly string connection;
        private readonly SchemaDb schema;
        private readonly Dictionary<string, MayCan> machines;
        private readonly IMayCansService service;
        private readonly IMainService main;
        public DateTime Base { get; }

        public Fixture(string connection, SchemaDb schema, DateTime? time = null)
        {
            this.connection = connection;
            this.schema = schema;
            var now = ScaleWorkshopHistory.BusinessNow().AddMinutes(-5);
            Base = time ?? now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
            machines = Enumerable.Range(1, 5).Select(i => new MayCan
            {
                Id = (98000000 + i).ToString(), DisplayName = "JOURNAL", WKv = AppKV.Hq, MaXuong = "1", ConnectionId = "C" + i,
                MaLo = "J_LO", MaSize = "20X20", MaThanhPham = "PERF", MaLoaiNguyenLieu = "DuaLUOI"
            }).ToDictionary(x => x.Id);
            service = Mock<IMayCansService>((m, a) => m.Name switch
            {
                "Find" => machines.GetValueOrDefault((string)a![0]!),
                "CommandSetNhanVien" => Task.FromResult(true),
                "AddItem" or "NotifyItemChanged" => null,
                _ => throw new Exception("Unexpected service: " + m.Name)
            });
            var cards = Cache("VmThe", new ObservableRangeCollection<TheTu> { new() { MaTheTu = Card, MaNhanVien = "J_GROUP" } });
            var people = Cache("VmNhanVien", new ObservableRangeCollection<NhanVienDaiThanh>
                { new() { MaNhanVien = "J_GROUP", IsNhom = true, IsHuman = true, Name = "Nhóm", MaHoSo = "J_GROUP" } });
            main = Mock<IMainService>((m, _) => m.Name switch
            {
                "get_VmThe" => cards, "get_VmNhanVien" => people, _ => throw new Exception("Unexpected main: " + m.Name)
            });
        }

        public void Seed()
        {
            foreach (var machine in machines.Values)
            {
                schema.Add(new LichSuXuongMayCan { MayCan = machine.Id, MaXuong = "1", TuThoiGian = new DateTime(2026, 10, 1) });
                schema.Add(new MayCan { Id = machine.Id, DisplayName = "JOURNAL", WKv = AppKV.Hq, MaXuong = "1", SCode = "", Par1 = "", Par2 = "", Par3 = "", Par4 = "" });
            }
            schema.Add(new TheTu { MaTheTu = Card, MaNhanVien = "J_GROUP", PCName = "TEST" });
            schema.Add(new NhanVienDaiThanh { MaNhanVien = "J_GROUP", MaHoSo = "J_GROUP", Name = "Nhóm", IsNhom = true, IsHuman = true });
            schema.SaveChanges();
        }

        public string Id(int machine, int second) => (98000000 + machine) + "." + Base.AddSeconds(second).ToString("yyyyMMddHHmmss");
        public Task<int> CountAsync(params int[] seconds)
        {
            var ids = seconds.SelectMany(s => Enumerable.Range(1, 5).Select(m => Id(m, s))).ToArray();
            return schema.Set<HQ_PhieuCan>().AsNoTracking().CountAsync(x => ids.Contains(x.Id));
        }

        public dbPMScontext Db() => new TestDb(connection, schema.Model);
        public dbPMScontext Unreachable() => new TestDb(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connection)
        {
            DataSource = @"(localdb)\RCQ_NoSuchInstance_" + Guid.NewGuid().ToString("N"), ConnectTimeout = 2, ConnectRetryCount = 0
        }.ConnectionString, schema.Model);

        private string Request(int machine, int second, string card, string state, decimal weight) => JsonConvert.SerializeObject(new DataLite
        {
            Id = Id(machine, second), NgayGio = Base.AddSeconds(second).ToString("yyyyMMddHHmmss"),
            TheId = card, Stated = state, TrongLuong = weight, TrongLuongTare = .71m
        });

        // Attendance is off: these checks are about the journal, shifts have their own harnesses.
        private CommitService Commit(Func<dbPMScontext> db) => new JournalCommit(service, main, db);

        public Task<Tuple<bool, string>> SendAsync(int machine, int second, string card = Card, string state = "ST",
            Func<dbPMScontext>? db = null) =>
            Commit(db ?? Db).CommitLite(Request(machine, second, card, state, 1.4m), new ClientInfo { Id = (98000000 + machine).ToString() }, "LITE");

        /// <summary>Full ChatHub path. Returns whether the hub aborted the connection.</summary>
        public async Task<bool> HubSendAsync(int machine, int second, bool sent, decimal weight = 1.4m)
        {
            var client = new ClientInfo { Id = (98000000 + machine).ToString(), WKv = AppKV.Hq, IsMayCan = true, IsActive = true };
            var users = Mock<IUserService>((m, _) => m.Name == "GetByConnectedId" ? client : throw new Exception(m.Name));
            var commit = Commit(Db);
            var router = new CommunicationService(users, commit, Options.Create(new ScaleAttendanceOptions()), service, attendanceMode: new AttendanceOff());
            var caller = Mock<ISingleClientProxy>((_, _) => sent ? Task.CompletedTask : Task.FromException(new IOException("connection lost")));
            var context = new CallerContext("C" + machine);
            using var hub = new ChatHub(users, router, commit, service, Mock<IConverterService>((m, _) => throw new Exception(m.Name)), NullLogger<ChatHub>.Instance)
            {
                Clients = Mock<IHubCallerClients>((m, _) => m.Name == "get_Caller" ? caller : throw new Exception(m.Name)),
                Context = context
            };
            var json = Request(machine, second, Card, "ST", weight);
            await hub.SendData("LITE", json.Length, json);
            return context.Aborted;
        }

        public TestController Controller() => new(service, main, Db);

        public JObject Backup(string time) => JObject.FromObject(new
        {
            Id = "98000001." + time, STT = 0, NgayGio = time, MayCan = "98000001", MaLo = "J_LO", MaSize = "20X20", MaThanhPham = "PERF",
            MaNhanVien = "J_GROUP", TrongLuongNhan = "1.400", TrongLuongTare = "0.000", TheId = Card, MaLoaiNguyenLieu = "DuaLUOI"
        });

        public DataCoummunication Wss(string time) => new()
        {
            Id = "98000001." + time, NgayGio = time, MayCan = "98000001", TheId = Card, MaLo = "J_LO", MaSize = "20X20",
            MaThanhPham = "PERF", MaLoaiNguyenLieu = "DuaLUOI", TrongLuong = 1.4m
        };

        private static object Cache(string property, object items)
        {
            var type = typeof(IMainService).GetProperty(property)!.PropertyType;
            var vm = RuntimeHelpers.GetUninitializedObject(type);
            type.GetField("items", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, items);
            return vm;
        }
    }

    private static T Mock<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, MockService>();
        ((MockService)(object)proxy).Handler = handler;
        return proxy;
    }

    private sealed class AttendanceOff : IAttendanceMode
    {
        public AttendanceModeState Current { get; } = new(false, 0, null, null, null);
        public event Action? Changed { add { } remove { } }
    }

    private sealed class JournalCommit(IMayCansService machines, IMainService main, Func<dbPMScontext> db)
        : CommitService(machines, null!, main, Options.Create(new ScaleAttendanceOptions()), new AttendanceOff())
    {
        protected override dbPMScontext CreateHqOnlineDb() => db();
    }

    private sealed class HoldCommit(bool after) : DbTransactionInterceptor
    {
        private static async Task HoldAsync()
        {
            Console.WriteLine("HOLDING");
            await Console.Out.FlushAsync();
            await Task.Delay(Timeout.Infinite);
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!after) await HoldAsync();
            return result;
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) => after ? HoldAsync() : Task.CompletedTask;
    }

    private sealed class FaultyStream(Action onFlush) : MemoryStream
    {
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.Run(onFlush, CancellationToken.None);
    }

    private sealed class CallerContext(string id) : HubCallerContext
    {
        public bool Aborted { get; private set; }
        public override string ConnectionId => id;
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() => Aborted = true;
    }
}
