using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using Emaily.BLL.DTOs;
using Emaily.BLL.Helpers.Interfaces;
using FileSignatures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using System.IO;

namespace Emaily.BLL.Helpers.Services
{
    public class AttachmentManager(IConfiguration configuration, ILoggerService logger) :  IAttachmentManager
    {
        private readonly ILoggerService _logger = logger;
        private readonly string _connectionString = configuration["BS_CONNECTION_STRING"] ??
                  throw new Exception("BS_CONNECTION_STRING is not configured in appsettings.json or environment variables.");
        private static readonly FileFormatInspector Inspector = new();

        public enum AttachmentSource
        {
            Invoice,
            Template,
        }

        private static string GetContainerName(AttachmentSource source)
        {
            return source switch
            {
                AttachmentSource.Invoice => "invoices",
                AttachmentSource.Template => "templates",
                _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
            };
        }

        public string? Add(IFormFile file, AttachmentSource attachmentSource)
        {
            if (file == null || file.Length == 0) return null;
            if (file.Length > 5 * 1024 * 1024) return null; // الحد الأقصى لحجم الملف 5 ميغابايت
            if (!IsValidFileSignature(file)) return null; // التحقق من صحة توقيع الملف

            string containerName = GetContainerName(attachmentSource);
            var blobServiceClient = new BlobServiceClient(_connectionString);
            var containerClient = blobServiceClient.GetBlobContainerClient(containerName);

            // الحاوية خاصة: مفيش وصول مجهول للملفات، والقراءة بتتم بالـ connection string بس
            containerClient.CreateIfNotExists(PublicAccessType.None);

            var uniqueFileName = Guid.NewGuid().ToString() + Path.GetExtension(file.FileName);
            var blobClient = containerClient.GetBlobClient(uniqueFileName);

            var safeType = GetContentType(Path.GetExtension(file.FileName));      // never trust file.ContentType
            using (var stream = file.OpenReadStream())
            {
                // الرفع المباشر المتزامن
                blobClient.Upload(stream, new BlobHttpHeaders { ContentType = safeType, ContentDisposition = containerName });
            }

            return blobClient.Uri.ToString();
        }

        public bool Delete(string fileUrl, AttachmentSource attachmentSource)
        {
            if (string.IsNullOrWhiteSpace(fileUrl)) return true;

            if (!Uri.TryCreate(fileUrl, UriKind.Absolute, out var uri))
                return true;

            string containerName = GetContainerName(attachmentSource);
            var blobServiceClient = new BlobServiceClient(_connectionString);
            var containerClient = blobServiceClient.GetBlobContainerClient(containerName);

            var fileName = Path.GetFileName(uri.LocalPath);
            var blobClient = containerClient.GetBlobClient(fileName);

            blobClient.DeleteIfExists();
            return true;
        }

        // مدة صلاحية رابط القراءة المؤقت اللي بيتبعت للفرونت
        private static readonly TimeSpan DefaultReadUrlLifetime = TimeSpan.FromMinutes(10);

        public string GetReadUrl(string fileUrl, TimeSpan? lifetime = null)
        {
            if (string.IsNullOrWhiteSpace(fileUrl)) return fileUrl;

            if (!Uri.TryCreate(fileUrl, UriKind.Absolute, out var uri))
                return fileUrl;

            try
            {
                var containerName = uri.Segments.Length > 1 ? uri.Segments[1].TrimEnd('/') : "";
                var fileName = Path.GetFileName(uri.LocalPath);

                var containerClient = new BlobServiceClient(_connectionString).GetBlobContainerClient(containerName);
                var blobClient = containerClient.GetBlobClient(fileName);

                return blobClient
                    .GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.Add(lifetime ?? DefaultReadUrlLifetime))
                    .ToString();
            }
            catch (Exception ex)
            {
                // لو الـ connection string مفيهوش مفتاح حساب (SAS فقط) التوليد بيفشل - منرجعش رابط مكسور للفرونت
                _logger.LogError(new Log(Guid.Empty, $"Failed to create a read SAS URL: {ex.Message}"));
                return string.Empty;
            }
        }


        public IFormFile? ConvertToIFormFile(string fileUrl)
        {
            if (string.IsNullOrWhiteSpace(fileUrl))
                return null;

            if (!Uri.TryCreate(fileUrl, UriKind.Absolute, out var uri))
            {
                _logger.LogError(new Log(Guid.Empty, $"Invalid URL format: {fileUrl}"));
                return null;
            }

            // استخراج اسم الحاوية ديناميكياً من الرابط (مثال: /invoices/file.jpg)
            var containerName = uri.Segments.Length > 1 ? uri.Segments[1].TrimEnd('/') : "";
            var fileName = Path.GetFileName(uri.LocalPath);

            var blobServiceClient = new BlobServiceClient(_connectionString);
            var containerClient = blobServiceClient.GetBlobContainerClient(containerName);
            var blobClient = containerClient.GetBlobClient(fileName);

            if (!blobClient.Exists())
            {
                _logger.LogError(new Log(Guid.Empty, $"File not found in blob storage: {fileUrl}"));
                return null;
            }

            // تحميل الملف في الذاكرة لإنشاء الـ IFormFile
            var memoryStream = new MemoryStream();
            blobClient.DownloadTo(memoryStream);
            memoryStream.Position = 0; // إعادة المؤشر للبداية لقراءته

            var properties = blobClient.GetProperties().Value;

            return new FormFile(memoryStream, 0, memoryStream.Length, containerName, fileName)
            {
                Headers = new HeaderDictionary(),
                ContentType = properties.ContentType ?? GetContentType(Path.GetExtension(fileName))
            };
        }

        public async Task<FileDto?> ConvertToFileDtoAsync(IFormFile? file)
        {
            if (file == null || !IsValidFileSignature(file))
                return null;

            using var memoryStream = new MemoryStream();
            await file.CopyToAsync(memoryStream);

            return new FileDto
            {
                Content = memoryStream.ToArray(),
                FileName = file.FileName,
                ContentType = file.ContentType,
                Name = file.Name
            };
        }

        public IFormFile? ConvertToIFormFile(FileDto? fileDto)
        {
            if (fileDto == null || fileDto.Content == null)
                return null;

            var stream = new MemoryStream(fileDto.Content);

            var formFile = new FormFile(stream, 0, stream.Length, fileDto.Name ?? "file", fileDto.FileName)
            {
                Headers = new HeaderDictionary(),
                ContentType = fileDto.ContentType
            };

            return formFile;
        }

        private static readonly Dictionary<string, string> AllowedMimeTypes = new()
        {
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".pdf"] = "application/pdf",
            [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            [".zip"] = "application/zip",
            [".txt"] = "text/plain"
        };

        // إضافات نصية مالهاش توقيع ثنائي، فبتتفحص بمحتواها
        private static readonly HashSet<string> SignaturelessTextExtensions =
            new(StringComparer.OrdinalIgnoreCase) { ".txt" };

        public bool IsValidFileSignature(IFormFile? file)
        {
            if (file == null || file.Length == 0)
                return false;

            var extension = Path.GetExtension(file.FileName)
                .ToLowerInvariant();

            if (!AllowedMimeTypes.TryGetValue(extension, out var expectedMimeType))
                return false;

            using var stream = file.OpenReadStream();

            // .txt مالوش magic bytes - بنتحقق إن المحتوى نص فعلي بدل التوقيع
            if (SignaturelessTextExtensions.Contains(extension))
                return LooksLikePlainText(stream);

            var detectedFormat = Inspector.DetermineFileFormat(stream);

            if (detectedFormat == null)
                return false;

            return string.Equals(
                detectedFormat.MediaType,
                expectedMimeType,
                StringComparison.OrdinalIgnoreCase
            );
        }

        private static bool LooksLikePlainText(Stream stream)
        {
            if (stream == null || !stream.CanRead)
                return false;

            Span<byte> buffer = stackalloc byte[8192];
            int read = stream.Read(buffer);

            if (read <= 0)
                return false;

            int start = 0;

            // اسمح بـ UTF-8 BOM في أول الملف
            if (read >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                start = 3;

            for (int i = start; i < read; i++)
            {
                byte b = buffer[i];

                if (b == 0x00) return false; // NUL = باينري
                if (b == 0x09 || b == 0x0A || b == 0x0D) continue;  // tab / CR / LF
                if (b < 0x20 || b == 0x7F) return false; // أوامر تحكم
            }

            return true;
        }


        static string GetContentType(string ext)
        {
            ext = ext.ToLowerInvariant();

            if (!AllowedMimeTypes.TryGetValue(ext, out var MimeType))
                return "application/octet-stream"; // نوع افتراضي للملفات غير المعروفة
            return MimeType;
        }
    }
}