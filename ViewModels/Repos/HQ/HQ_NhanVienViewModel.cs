using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Models.Repos;
using Models.Repos.Models;

namespace ViewModels.Repos.HQ
{
    public partial class HQ_NhanVienViewModel : ObservableObject
    {
        private static HQ_NhanVienViewModel instance;
        public static HQ_NhanVienViewModel Instance => instance ??= new HQ_NhanVienViewModel();
        private HQ_NhanVienViewModel()
        {
            try
            {
                //Reload();

            }
            catch (Exception e)
            {
                
            }
        }
        public List<HQ_NhanVien_D> GetDs(string Ngay,int PageIndex,int PageSize, bool excludeExistingProfiles = false)
        {
            using var db = new dbPMScontext();
            DateTime date = new DateTime();
            try
            {
                date = DateTime.ParseExact(Ngay, "yyyyMMddHHmmss",CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                throw ex;
            }
            var candidates = db.HqNhanVienDs.Where(x => x.MNgay.Date >= date.Date);
            // An old deletion notice must not remove an active, re-created ID from an HQ scale.
            if (excludeExistingProfiles)
                candidates = candidates.Where(deleted => !db.NhanVienDaiThanh.Any(current => current.MaNhanVien == deleted.MaNhanVien));
            return candidates.OrderByDescending(x => x.MNgay).ThenByDescending(x => x.Id)
                .Skip((PageIndex - 1) * PageSize).Take(PageSize).ToList();
        }

        public List<HQ_NhanVien_U> GetUs(string Ngay,int PageIndex,int PageSize, bool useCurrentProfile = false)
        {
            using var db = new dbPMScontext();
            DateTime date = new DateTime();
            try
            {
                date = DateTime.ParseExact(Ngay, "yyyyMMddHHmmss",CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                throw ex;
            }
            var latestDates = db.HqNhanVienUs
                .Where(x => x.MNgay.Date >= date.Date)
                .GroupBy(x => x.MaNhanVien)
                .Select(g => new { MaNhanVien = g.Key, MaxId = g.Max(x => x.Id) });

            var query = from hq in db.HqNhanVienUs.Where(x => x.MNgay.Date >= date.Date) 
                join latest in latestDates
                    on new { hq.MaNhanVien, hq.Id } 
                    equals new { latest.MaNhanVien, Id = latest.MaxId }
                orderby hq.MNgay descending, hq.Id descending
                select hq;

            if (useCurrentProfile)
            {
                // A journal row is an update signal, not the authoritative employee profile.
                // Never undo a repair with values from an older journal entry.
                return (from update in query
                        join current in db.NhanVienDaiThanh on update.MaNhanVien equals current.MaNhanVien
                        orderby update.MNgay descending, update.Id descending
                        select new HQ_NhanVien_U { Id = update.Id, MaNhanVien = current.MaNhanVien,
                            MaHoSo = current.MaHoSo, Name = current.Name, IsPhucVu = current.IsPhucVu,
                            IsBanKiem = current.IsBanKiem, MNgay = current.MNgay })
                    .Skip((PageIndex - 1) * PageSize).Take(PageSize).ToList();
            }

            var result = query.Skip((PageIndex - 1) * PageSize)
                .Take(PageSize)
                .ToList();
            return result;
        }
    }
}
