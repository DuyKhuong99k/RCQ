using Dao.Repos;
using Handlers;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using Services;
using Vars;
using ViewModels.Repos.Hubs.IServices;

namespace PMSHub.Controllers;

[ApiController]
[Route("api/[controller]/[action]")]
public class DeviceController(
    IMayCansService mayCansService,
    Database database) : Controller
{
    [HttpPost]
    public IActionResult PostInfo([FromBody] object data)
    {
        var errorCode = "";
        HqTicketTrace? diagnostic = null;

        var result = ErrorHandler.Handle(() =>
        {
            var jsonString = data.ToString() ?? "";
            var jObject = JObject.Parse(jsonString);

            if (!System.Net.IPAddress.TryParse((string?)jObject["ip"], out var ip) ||
                System.Net.IPAddress.Any.Equals(ip) || System.Net.IPAddress.IPv6Any.Equals(ip) ||
                System.Net.IPAddress.IsLoopback(ip))
                throw new ArgumentException("Địa chỉ IP cân không hợp lệ.");
            var mayCanId = (string)(jObject["id"] ?? "")!;
            var displayName = (string)(jObject["displayname"] ?? "")!;

            var mayCan = mayCansService.Find(mayCanId);

            if (mayCan == null)
            {
                throw new Exception(errorCode);
            }

            if (mayCan.WKv == AppKV.Hq)
                diagnostic = ScaleTraceJournal.Shared.Receive(mayCan.MaXuong, mayCanId, "POST /api/device/postinfo",
                    request: jsonString);

            mayCan.IPAddr = ip.ToString();

            if (displayName != "")
            {
                mayCan.DisplayName = displayName;
            }

            mayCansService.NotifyItemChanged(mayCan);
        });

        if (!result.IsSuccess)
        {
            diagnostic?.Mark("HTTP_RESULT", "HTTP 400");
            return BadRequest(new
            {
                Status = $"Error: {DateTime.Now:yyyyMMddHHmmss}"
            });
        }

        var response = new { Status = $"Data received {DateTime.Now:yyyyMMddHHmmss}" };
        diagnostic?.Mark("HTTP_RESULT", "HTTP 200", response);
        return Ok(response);
    }

    [HttpPost]
    public IActionResult Heartbeat([FromBody] HeartbeatRequest request)
    {
        HqTicketTrace? diagnostic = null;
        if (ScaleTraceJournal.Shared.HasActive)
        {
            var id = request.Device.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (ScaleTraceJournal.Shared.Targets(id) && mayCansService.Find(id) is { WKv: AppKV.Hq } scale)
                diagnostic = ScaleTraceJournal.Shared.Receive(scale.MaXuong, id, "POST /api/device/heartbeat");
        }
        var updated = database.UpdateDeviceHeartbeat(request.Device);
        if (!updated)
        {
            diagnostic?.Mark("HTTP_RESULT", "HTTP 404");
            return NotFound(new
            {
                Status = "Device not found",
                Device = request.Device
            });
        }

        diagnostic?.Mark("HTTP_RESULT", "HTTP 200");
        return Ok(new { Status = "OK" });
    }

    public sealed class HeartbeatRequest
    {
        public long Device { get; set; }
    }
}
