/* PMS_HQ - tạo index ScaleAttendanceScan(ThoiGian) INCLUDE(VaoId).
   Chạy ngoài giờ sản xuất, TRƯỚC khi deploy bản PMSHub có Step 8 (rút ngắn thời gian giữ khóa).
   Trong lúc tạo index, bảng ScaleAttendanceScan bị khóa: chấm công tại cân phải chờ, có thể timeout.
   Chỉ thêm index. Không sửa, không xóa dữ liệu, không đổi cột.
   Có thể chạy lại. Đã có index tương đương dưới tên khác thì báo tên đó và không tạo thêm.
   Chờ khóa quá 15 giây thì dừng, không tạo gì; chạy lại khi máy cân đã nghỉ.
   Không dùng ONLINE=ON vì bản Standard/Express không hỗ trợ. */
USE [PMS_HQ];
GO
SET ANSI_NULLS, ANSI_PADDING, ANSI_WARNINGS, ARITHABORT, CONCAT_NULL_YIELDS_NULL, QUOTED_IDENTIFIER ON;
SET NUMERIC_ROUNDABORT OFF;
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 15000;
BEGIN TRY
    DECLARE @table int, @same sysname, @message nvarchar(400);
    -- USE lỗi thì SSMS vẫn chạy tiếp ở database đang mở: phải chặn ở đây.
    IF DB_NAME() <> N'PMS_HQ'
        THROW 51000, N'Không ở database PMS_HQ. Chưa tạo gì.', 1;
    SET @table = OBJECT_ID(N'dbo.ScaleAttendanceScan', N'U');
    IF @table IS NULL
        THROW 51001, N'Thiếu bảng ScaleAttendanceScan. Kiểm tra đúng database, chạy 20261018-HqOnlineWorkContext.sql trước.', 1;
    IF COL_LENGTH(N'dbo.ScaleAttendanceScan', N'ThoiGian') IS NULL OR COL_LENGTH(N'dbo.ScaleAttendanceScan', N'VaoId') IS NULL
        THROW 51002, N'Bảng ScaleAttendanceScan thiếu cột ThoiGian hoặc VaoId. Chưa tạo gì.', 1;

    BEGIN TRANSACTION;
    -- Tương đương: đang bật, không lọc, ThoiGian là cột khóa đầu tiên và có VaoId trong index.
    SELECT TOP(1) @same = i.name
    FROM sys.indexes i
    JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id AND k.key_ordinal = 1
        AND k.column_id = COLUMNPROPERTY(@table, N'ThoiGian', 'ColumnId')
    WHERE i.object_id = @table AND i.type IN (1, 2) AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.has_filter = 0
      AND (i.type = 1 OR EXISTS (SELECT 1 FROM sys.index_columns c WHERE c.object_id = i.object_id AND c.index_id = i.index_id
            AND c.column_id = COLUMNPROPERTY(@table, N'VaoId', 'ColumnId')))
    ORDER BY CASE WHEN i.name = N'IX_ScaleAttendanceScan_ThoiGian' THEN 0 ELSE 1 END, i.index_id;

    IF @same IS NOT NULL
    BEGIN
        SET @message = N'Đã có index tương đương: ' + @same + N'. Không tạo thêm.';
        PRINT @message;
    END
    ELSE IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = @table AND name = N'IX_ScaleAttendanceScan_ThoiGian')
        THROW 51003, N'IX_ScaleAttendanceScan_ThoiGian đã có nhưng sai cột hoặc đang bị tắt. Chưa đổi gì, cần DBA kiểm tra.', 1;
    ELSE
    BEGIN
        EXEC(N'CREATE INDEX IX_ScaleAttendanceScan_ThoiGian
               ON dbo.ScaleAttendanceScan(ThoiGian) INCLUDE(VaoId)');
        PRINT N'Đã tạo index IX_ScaleAttendanceScan_ThoiGian.';
    END;
    COMMIT TRANSACTION;
    SET LOCK_TIMEOUT -1;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    SET LOCK_TIMEOUT -1;
    THROW;
END CATCH;
GO
-- Kết quả: phải có ít nhất một dòng KetQua = ĐÃ CÓ.
SELECT DB_NAME() AS DatabaseName,
    CASE WHEN i.name IS NULL THEN N'CHƯA CÓ'
        WHEN i.is_disabled = 0 AND i.has_filter = 0 AND (i.type = 1 OR EXISTS (SELECT 1 FROM sys.index_columns c
            WHERE c.object_id = i.object_id AND c.index_id = i.index_id AND COL_NAME(c.object_id, c.column_id) = N'VaoId'))
        THEN N'ĐÃ CÓ' ELSE N'KHÔNG DÙNG ĐƯỢC' END AS KetQua,
    i.name AS IndexName,
    CASE WHEN i.is_disabled = 0 THEN 1 WHEN i.is_disabled = 1 THEN 0 END AS DaBat,
    STUFF((SELECT N',' + COL_NAME(c.object_id, c.column_id) FROM sys.index_columns c
        WHERE c.object_id = i.object_id AND c.index_id = i.index_id AND c.key_ordinal > 0
        ORDER BY c.key_ordinal FOR XML PATH('')), 1, 1, N'') AS CotKhoa,
    STUFF((SELECT N',' + COL_NAME(c.object_id, c.column_id) FROM sys.index_columns c
        WHERE c.object_id = i.object_id AND c.index_id = i.index_id AND c.is_included_column = 1
        ORDER BY c.index_column_id FOR XML PATH('')), 1, 1, N'') AS CotKem,
    (SELECT SUM(p.row_count) FROM sys.dm_db_partition_stats p WHERE p.object_id = i.object_id AND p.index_id = i.index_id) AS SoDong,
    (SELECT CONVERT(decimal(18,1), SUM(p.used_page_count) / 128.0) FROM sys.dm_db_partition_stats p
        WHERE p.object_id = i.object_id AND p.index_id = i.index_id) AS DungLuongMB
FROM (SELECT 1 AS x) one
LEFT JOIN sys.indexes i ON i.object_id = OBJECT_ID(N'dbo.ScaleAttendanceScan', N'U') AND i.type IN (1, 2)
    AND EXISTS (SELECT 1 FROM sys.index_columns c WHERE c.object_id = i.object_id AND c.index_id = i.index_id
        AND c.key_ordinal = 1 AND COL_NAME(c.object_id, c.column_id) = N'ThoiGian');
GO
/* Hoàn tác (chỉ xóa index, không mất dữ liệu; deploy lại bản PMSHub trước Step 8 trước khi chạy):
USE [PMS_HQ];
GO
SET LOCK_TIMEOUT 15000;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.ScaleAttendanceScan') AND name = N'IX_ScaleAttendanceScan_ThoiGian')
    DROP INDEX IX_ScaleAttendanceScan_ThoiGian ON dbo.ScaleAttendanceScan;
SET LOCK_TIMEOUT -1;
GO
*/
