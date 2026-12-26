using AppViewModels;
using Blazored.LocalStorage;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.EntityFrameworkCore;
using Models.Repos;
using Newtonsoft.Json.Serialization;
using PMSHub.Components;
using Syncfusion.Blazor;
using Syncfusion.Licensing;
using ViewModels.Repos.Hubs;
using ViewModels.Repos.Hubs.IServices;
using Services;
using Dapper;
using Newtonsoft.Json;
using PMSHub.Components.Pages;
using ToolsEx;
using Microsoft.AspNetCore.DataProtection;
using PMSHub.Middlewares;
using Dao.Repos;

// Đảm bảo thread pool có sẵn ít nhất 100 worker/IO threads để xử lý tải đột biến khi nhiều cân kết nối/quẹt thẻ đồng thời
ThreadPool.SetMinThreads(100, 100);

var builder = WebApplication.CreateBuilder(args);
// Private, persisted operator setting; never place credentials/settings under wwwroot.
builder.Services.AddSingleton(_ => new AttendanceModeStore(
    Path.Combine(builder.Environment.ContentRootPath, "App_Data", "attendance-mode.json")));
builder.Services.AddSingleton<IAttendanceMode>(services => services.GetRequiredService<AttendanceModeStore>());
builder.Services.AddSingleton<IAttendanceAdministratorVerifier, SqlAttendanceAdministratorVerifier>();
builder.Services.AddSingleton<AttendanceModeManager>();
// Initialize both DAO/EF before hosted services can issue their first query.
// Fail before accepting firmware traffic when settings/SQL are unavailable.
await HqDatabaseStartup.InitializeAsync(builder.Environment.ContentRootPath);
builder.Services.AddScoped<Database>();
// Outside wwwroot. The journal never stops startup or a ticket when the folder is not writable.
HqTicketJournal.Shared.Start(Path.Combine(builder.Environment.ContentRootPath, "App_Data", "ticket-journal"));
builder.Services.AddSingleton(HqTicketJournal.Shared);
builder.Services.AddHostedService<HqTicketRecheckService>();
builder.Services.AddHostedService<DeviceHeartbeatMonitor>();
builder.Services.AddHostedService<ScaleAttendanceDayCloseService>();
builder.Services.AddHostedService<WorkshopAttendanceDayCloseService>();
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();

var dataProtectionKeysPath = Path.Combine(builder.Environment.ContentRootPath, "DataProtection-Keys");
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath))
    .SetApplicationName("PMSHub");
// Đăng ký HttpClient factory
builder.Services.AddHttpClient();
builder.Services.AddScoped<PMSHub.ReportImport.ScaleReportSync>();
builder.Services.AddHttpClient("ScaleReportSync").ConfigurePrimaryHttpMessageHandler(() =>
    new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddServerSideBlazor().AddCircuitOptions(o =>
{
    //if (app.Environment.IsDevelopment()) //Only add details when debugging.
    //{
    o.DetailedErrors = true;
    //}
});
SqlMapper.AddTypeHandler(new Models.Repos.Handler.DateOnlyTypeHandler());
SqlMapper.AddTypeHandler(new Models.Repos.Handler.TimeOnlyTypeHandler());

builder.Services.AddHttpContextAccessor();
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.IdleTimeout = TimeSpan.FromHours(8);
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
});
// ValidateAntiForgeryToken của form đăng xuất cần dịch vụ MVC ViewFeatures;
// AddControllers() riêng lẻ không đăng ký authorization filter này.
builder.Services.AddControllersWithViews().AddNewtonsoftJson(o =>
{
    o.SerializerSettings.ContractResolver = new DefaultContractResolver
    {
        NamingStrategy = new DefaultNamingStrategy
        {
            ProcessDictionaryKeys = false,
            OverrideSpecifiedNames = false
        }
    };
    o.SerializerSettings.DefaultValueHandling = DefaultValueHandling.Ignore;
    o.SerializerSettings.NullValueHandling = NullValueHandling.Ignore;

});
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll",
        builder =>
        {

            builder.WithOrigins("https://*")
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials(); // Cho phép truy cập có credentials
        });
});
builder.Services.AddSyncfusionBlazor();
builder.Services.AddBlazoredLocalStorage();
builder.Services.AddSignalR(options =>
{
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);         // Server gửi ping mỗi 15s
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(30);
});
builder.Services.AddSingleton<MainViewModel>();
builder.Services.AddSingleton<IMainService, MainViewModel>();
builder.Services.AddSingleton<HubEmployeeCardCatalog>();
builder.Services.AddSingleton<IHubEmployeeCardCatalog>(services => services.GetRequiredService<HubEmployeeCardCatalog>());
builder.Services.AddOptions<HubEmployeeCardCatalogMonitorOptions>()
    .Bind(builder.Configuration.GetSection("EmployeeCardCatalogRefresh"));
builder.Services.AddHostedService<HubEmployeeCardCatalogMonitor>();
builder.Services.AddSingleton<AppModels.CatalogSignalQueue>();
builder.Services.AddOptions<HubCatalogSignalOptions>().Bind(builder.Configuration.GetSection("HubCatalogNotifications"));
builder.Services.AddHostedService<HubCatalogSignalWorker>();
builder.Services.AddSingleton<HqEmployeeReplay>();
builder.Services.AddSingleton<ICoiService, CoiService>();
builder.Services.AddSingleton<IMayCansService, MayCansService>();
builder.Services.AddSingleton(typeof(HighThroughputQueue<>));

builder.Services.AddSingleton<ICommunicationService, CommunicationService>();
builder.Services.AddOptions<ScaleAttendanceOptions>()
    .Bind(builder.Configuration.GetSection("ScaleAttendance"))
    .Validate(x => x.MaxShiftHours >= 1 && x.MaxShiftHours <= 24,
        "ScaleAttendance:MaxShiftHours phải từ 1 đến 24.")
    .ValidateOnStart();
builder.Services.AddSingleton<ICommitService, CommitService>();
builder.Services.AddSingleton<IUserService, UserService>();

builder.Services.AddScoped<IDeviceViewService, DeviceViewService>();
builder.Services.AddScoped<ICoiViewService, CoiViewService>();
builder.Services.AddScoped<ILoginService, LoginService>();
builder.Services.AddScoped<ISessionService, SesssionService>();
builder.Services.AddScoped<HubEmployeeManager>();
builder.Services.AddScoped<ICardService, CardService>();
builder.Services.AddScoped<IMessageService, MessageService>();
builder.Services.AddScoped<IToastService,ToastService>();

builder.Services.AddTransient<IConverterService, ConverterService>();
builder.Services.AddTransient<IPLCService, PLCService>();


builder.WebHost.ConfigureKestrel(o =>
{
    o.ConfigureHttpsDefaults(o => { o.ClientCertificateMode = ClientCertificateMode.NoCertificate; });
});
//builder.Services.AddDbContext<dbPMScontext>(options =>
//{
//    options.UseSqlServer(Base.Ins.ConnectionString,
//        sqlOptions =>
//        {
//            sqlOptions.EnableRetryOnFailure(
//                5,
//                TimeSpan.FromSeconds(30),
//                null);
//        }
//    );
//});
var app = builder.Build();
_ = app.Services.GetRequiredService<IAttendanceMode>().Current; // Validate persisted state before accepting traffic.
// #if DEBUG
// if (Environment.MachineName== "NP")
// {
//25.xx
SyncfusionLicenseProvider.RegisterLicense(
    "Ngo9BigBOggjHTQxAR8/V1NBaF5cXmZCf1FpRmJGdld5fUVHYVZUTXxaS00DNHVRdkdnWXtcdHRWQmFfVUx0XUM=");
////23.xx
//Syncfusion.Licensing.SyncfusionLicenseProvider.RegisterLicense("Ngo9BigBOggjHTQxAR8/V1NHaF5cXmVCf1FpRmJGdld5fUVHYVZUTXxaS00DNHVRdkdnWXxfdnRVRmlcUkV/WEQ=");
// }
// #else
// //23.xx
// Syncfusion.Licensing.SyncfusionLicenseProvider.RegisterLicense("Ngo9BigBOggjHTQxAR8/V1NBaF5cXmZCf1FpRmJGdld5fUVHYVZUTXxaS00DNHVRdkdnWXtcdHRWQmFfVUx0XUM=");
// #endif

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

// Chặn URL đăng nhập không xác thực trước khi tạo session/render component.
app.UseMiddleware<LegacyLoginRedirectMiddleware>();
app.UseWebSockets();
app.UseRouting();
//app.UseResponseCompression();

//app.UseHttpsRedirection();

app.UseStaticFiles();
app.UseAntiforgery();
app.UseSession(); 

// Bảo vệ trực tiếp các trang quản trị ngay từ HTTP request đầu tiên.
// Điều này tránh việc trang được render trước khi AuthenticatedComponent kiểm tra session.
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value?.TrimEnd('/');
    var requiresLogin = path?.Equals("/Devices", StringComparison.OrdinalIgnoreCase) == true
                        || path?.Equals("/WorkshopDevices", StringComparison.OrdinalIgnoreCase) == true;

    if (requiresLogin)
    {
        var userId = context.Session.GetString("UserId");
        if (string.IsNullOrWhiteSpace(userId) || userId == "-1")
        {
            var returnUrl = context.Request.PathBase + context.Request.Path + context.Request.QueryString;
            context.Response.Redirect($"/api/loginlocal/?returnUrl={Uri.EscapeDataString(returnUrl)}");
            return;
        }
    }

    await next();
});

app.UseAuthorization();

// Giữ nguyên request body chấm công để có thể xem chính xác chuỗi máy đã gửi.
// Sau khi đọc, middleware tua stream về đầu nên không làm thay đổi model binding.
app.UseMiddleware<ChamCongRawBodyMiddleware>();

// Th�m middleware session v�o pipeline
app.MapControllers();
app.MapHub<ChatHub>("chathub");
app.MapHub<WorkshopHub>("workshophub");

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
