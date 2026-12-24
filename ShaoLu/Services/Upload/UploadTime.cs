using System;
using System.Globalization;

namespace ShaoLu.Services.Upload
{
    /// <summary>上传记录使用的时间格式：ISO-8601 且始终带本地时区偏移。</summary>
    public static class UploadTime
    {
        public static string Format(DateTime dateTime)
        {
            if (dateTime.Kind == DateTimeKind.Utc)
                return new DateTimeOffset(dateTime).ToString("O", CultureInfo.InvariantCulture);

            DateTime local = DateTime.SpecifyKind(dateTime, DateTimeKind.Unspecified);
            return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local))
                .ToString("O", CultureInfo.InvariantCulture);
        }
    }
}
