using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Vars;
using ViewModels.Repos.Hubs.IServices;

namespace PMSHub.Controllers;

[Route("api/[controller]/[action]")]
[ApiController]
public class LoController(IMainService mainService, IMayCansService mayCansService) : ControllerBase
{
    private static readonly string[] LotDateFormats = ["yyyyMMdd", "yyyyMMddHHmmss"];

    private static bool TryReadLotFilter(string? input, out string day, out string? machineId)
    {
        input ??= "";
        var index = input.IndexOf('=', StringComparison.Ordinal);
        var parts = index < 0 ? null : input[(index + 1)..].Split(',');
        machineId = parts?.FirstOrDefault();
        var value = parts?.LastOrDefault() ?? input;
        if (DateTime.TryParseExact(value, LotDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            day = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            return true;
        }

        day = "";
        return false;
    }

    private BadRequestObjectResult InvalidLotDate() =>
        BadRequest(new { message = "Ngày tải lô không hợp lệ. Dùng yyyyMMdd hoặc yyyyMMddHHmmss." });

    [HttpGet]
    public IActionResult GetDs(string Ngay, int PageIndex, int PageSize)
    {
        if (!TryReadLotFilter(Ngay, out var mNgay, out var mayCanId)) return InvalidLotDate();
        if (mayCanId == null)
        {
            var items = mainService.VmLoHq.GetDs(mNgay, PageIndex, PageSize);
            var json = new
            {
                data = items.Select(x => new
                {
                   Id = x.LoId, MNgay = x.MNgay.ToString("yyyyMMdd"), x.SuDung,
                    NgayNguyenLieu = $"{x.MNgay.ToString("yyyyMMddHHmmss")}"
                }),
                total = items.Count,
                PageIndex
            };

            return Ok(json);
        }

        var mayCan = mayCansService.Find(mayCanId);
        if (mayCan != null)
            
        {
            //case AppKV.Main:
            //case AppKV.DauAo:
            //case AppKV.NguyenLieu:
            //case AppKV.BTPFillet:
            //case AppKV.TPFillet:
            //case AppKV.BTPFilletv2:
            //case AppKV.TPFilletv2:
            //case AppKV.PhuPham:
            //case AppKV.BTPDinhHinh:
            //case AppKV.TPDinhHinh:
            //case AppKV.XepKhuon:
            //case AppKV.BaoTu:
            //case AppKV.CaoThit:
            //case AppKV.XepKhuonRaCoi:
            //case AppKV.XepKhuonPhu:
            //case AppKV.XepKhuonKXL:
            //case AppKV.PhuPhamv2:
            //    var itemsppv2 = mainService.VmLoHq.Gets(Ngay, PageIndex, PageSize);
            //    var jsonppv2 = new
            //    {
            //        data = itemsppv2.Select(x => new
            //        {
            //            x.Id, MNgay = x.MNgay.ToString("yyyyMMdd"), x.SuDung,
            //            NgayNguyenLieu = $"{x.MNgay.ToString("yyyyMMddHHmmss")}"
            //        }),
            //        total = itemsppv2.Count,
            //        PageIndex
            //    };

            //    return Ok(jsonppv2);
            //    break;
            //case AppKV.Hq:
            var items = mainService.VmLoHq.GetDs(mNgay, PageIndex, PageSize);
            var json = new
            {
                data = items.Select(x => new
                {
                    Id =  x.LoId, MNgay = x.MNgay.ToString("yyyyMMdd"), x.SuDung,
                    NgayNguyenLieu = $"{x.MNgay.ToString("yyyyMMddHHmmss")}"
                }),
                total = items.Count,
                PageIndex
            };

            return Ok(json);
            //break;
        }

        return NotFound("Not Found");
    }

    [HttpGet]
    public IActionResult Gets(string Ngay, int PageIndex, int PageSize)
    {
        if (!TryReadLotFilter(Ngay, out var mNgay, out var mayCanId)) return InvalidLotDate();
        if (mayCanId == null)
        {
            var items = mainService.VmLoHq.Gets(mNgay, PageIndex, PageSize);
            var json = new
            {
                data = items.Select(x => new
                {
                    x.Id, MNgay = x.MNgay.ToString("yyyyMMdd"), x.SuDung,
                    NgayNguyenLieu = $"{x.MNgay.ToString("yyyyMMddHHmmss")}"
                }),
                total = items.Count,
                PageIndex
            };

            return Ok(json);
        }

        var mayCan = mayCansService.Find(mayCanId);
        if (mayCan != null)
            
        {
            // case AppKV.Main:
            // case AppKV.DauAo:
            // case AppKV.NguyenLieu:
            // case AppKV.BTPFillet:
            // case AppKV.TPFillet:
            // case AppKV.BTPFilletv2:
            // case AppKV.TPFilletv2:
            // case AppKV.PhuPham:
            // case AppKV.BTPDinhHinh:
            // case AppKV.TPDinhHinh:
            // case AppKV.XepKhuon:
            // case AppKV.BaoTu:
            // case AppKV.CaoThit:
            // case AppKV.XepKhuonRaCoi:
            // case AppKV.XepKhuonPhu:
            // case AppKV.XepKhuonKXL:
            // case AppKV.PhuPhamv2:
            //     var itemsppv2 = mainService.VmLoHq.Gets(Ngay, PageIndex, PageSize);
            //     var jsonppv2 = new
            //     {
            //         data = itemsppv2.Select(x => new
            //         {
            //             x.Id, MNgay = x.MNgay.ToString("yyyyMMdd"), x.SuDung,
            //             NgayNguyenLieu = $"{x.MNgay.ToString("yyyyMMddHHmmss")}"
            //         }),
            //         total = itemsppv2.Count,
            //         PageIndex
            //     };
            //
            //     return Ok(jsonppv2);
            //     break;
            // case AppKV.Hq:
            switch (mainService.VmApp.LoKv)
            {
                case AppKV.Main:
                case AppKV.DauAo:
                case AppKV.NguyenLieu:
                {
                    var items = mainService.VmLoHq.GetsLastWithSize(mayCan.MaXuong); //(mNgay, PageIndex, PageSize);
                    var json = new
                    {
                        data = items.Select(x => new
                        {
                            Id =  x.Item2, MNgay = x.Item1?.ToString("yyyyMMdd"), SuDung = true,
                            NgayNguyenLieu = $"{x.Item1?.ToString("yyyyMMddHHmmss")}"
                        }),
                        total = items.Count,
                        PageIndex
                    };

                    return Ok(json);
                }
                case AppKV.BTPFillet:
                case AppKV.TPFillet:
                case AppKV.BTPFilletv2:
                case AppKV.TPFilletv2:
                case AppKV.PhuPham:
                case AppKV.BTPDinhHinh:
                case AppKV.TPDinhHinh:
                case AppKV.XepKhuon:
                case AppKV.BaoTu:
                case AppKV.CaoThit:
                case AppKV.XepKhuonRaCoi:
                case AppKV.XepKhuonPhu:
                case AppKV.XepKhuonKXL:
                case AppKV.PhuPhamv2:
                {
                    var itemsppv2 = mainService.VmLoHq.Gets(mNgay, PageIndex, PageSize);
                    var jsonppv2 = new
                    {
                        data = itemsppv2.Select(x => new
                        {
                            x.Id, MNgay = x.MNgay.ToString("yyyyMMdd"), x.SuDung,
                            NgayNguyenLieu = $"{x.MNgay.ToString("yyyyMMddHHmmss")}"
                        }),
                        total = itemsppv2.Count,
                        PageIndex
                    };

                    return Ok(jsonppv2);
                    break;
                }
                   
                case AppKV.Hq:
                {
                    var items = mainService.VmLoHq.Gets(mNgay, PageIndex, PageSize);
                    var json = new
                    {
                        data = items.Select(x => new
                        {
                            Id =  x.Id, MNgay = x.MNgay.ToString("yyyyMMdd"), x.SuDung,
                            NgayNguyenLieu = $"{x.MNgay.ToString("yyyyMMddHHmmss")}"
                        }),
                        total = items.Count,
                        PageIndex
                    };

                    return Ok(json);
                }
                   
            }
            
            //break;
        }

        return NotFound("Not Found");
        //switch (Ngay)
        //{
        //    case nameof(AppKV.Hq):
        //        var items = mainService.VmLoHq.Gets(Ngay, PageIndex, PageSize);
        //        var json = new
        //        {
        //            data = items.Select(x => new
        //            {
        //                x.Id, MNgay = x.MNgay.ToString("yyyyMMdd"), x.SuDung,
        //                NgayNguyenLieu = $"{x.MNgay.ToString("yyyyMMddHHmmss")}"
        //            }),
        //            total = items.Count,
        //            PageIndex
        //        };

        //        return Ok(json);
        //        break;
        //    default:
        //        var itemdefauts = mainService.VmLo.Gets(mainService.VmXiNghiep.SelectedItem?.Ma ?? "")
        //            .Skip((PageIndex - 1) * PageSize).Take(PageSize).ToList();
        //        var jsondefauts = new
        //        {
        //            data = itemdefauts.Select(x => new
        //            {
        //                Id = x, MNgay = DateTime.Now.ToString("yyyyMMdd"), SuDung = true,
        //                NgayNguyenLieu = $"{DateTime.Now.ToString("yyyyMMddHHmmss")}"
        //            }),
        //            total = itemdefauts.Count,
        //            PageIndex
        //        };
        //        return Ok(jsondefauts);
        //        break;
        //}

        //return NotFound("Not Found");
    }

    [HttpGet]
    public IActionResult GetUs(string Ngay, int PageIndex, int PageSize)
    {
        if (!TryReadLotFilter(Ngay, out var mNgay, out var mayCanId)) return InvalidLotDate();
        if (mayCanId == null)
        {
            var items = mainService.VmLoHq.GetUs(mNgay, PageIndex, PageSize);
            var json = new
            {
                data = items.Select(x => new
                {
                    Id =  x.LoId, MNgay = x.MNgay.ToString("yyyyMMdd"), x.SuDung,
                    NgayNguyenLieu = $"{x.MNgay.ToString("yyyyMMddHHmmss")}"
                }),
                total = items.Count,
                PageIndex
            };

            return Ok(json);
        }

        var mayCan = mayCansService.Find(mayCanId);
        if (mayCan != null)
            
        {
            //case AppKV.Main:
            //case AppKV.DauAo:
            //case AppKV.NguyenLieu:
            //case AppKV.BTPFillet:
            //case AppKV.TPFillet:
            //case AppKV.BTPFilletv2:
            //case AppKV.TPFilletv2:
            //case AppKV.PhuPham:
            //case AppKV.BTPDinhHinh:
            //case AppKV.TPDinhHinh:
            //case AppKV.XepKhuon:
            //case AppKV.BaoTu:
            //case AppKV.CaoThit:
            //case AppKV.XepKhuonRaCoi:
            //case AppKV.XepKhuonPhu:
            //case AppKV.XepKhuonKXL:
            //case AppKV.PhuPhamv2:
            //    var itemsppv2 = mainService.VmLoHq.Gets(Ngay, PageIndex, PageSize);
            //    var jsonppv2 = new
            //    {
            //        data = itemsppv2.Select(x => new
            //        {
            //            x.Id, MNgay = x.MNgay.ToString("yyyyMMdd"), x.SuDung,
            //            NgayNguyenLieu = $"{x.MNgay.ToString("yyyyMMddHHmmss")}"
            //        }),
            //        total = itemsppv2.Count,
            //        PageIndex
            //    };

            //    return Ok(jsonppv2);
            //    break;
            //case AppKV.Hq:
            var items = mainService.VmLoHq.GetUs(mNgay, PageIndex, PageSize);
            var json = new
            {
                data = items.Select(x => new
                {
                    Id =  x.LoId, MNgay = x.MNgay.ToString("yyyyMMdd"), x.SuDung,
                    NgayNguyenLieu = $"{x.MNgay.ToString("yyyyMMddHHmmss")}"
                }),
                total = items.Count,
                PageIndex
            };

            return Ok(json);
            //break;
        }

        return NotFound("Not Found");
    }
}
