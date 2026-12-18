using Emaily.BLL.DTOs;
using Emaily.BLL.DTOs.Template;
using Emaily.BLL.Helpers;
using Emaily.BLL.Helpers.Interfaces;
using Emaily.BLL.Helpers.Services;
using Emaily.BLL.Interfaces;
using Emaily.DAL.Entities;
using Emaily.DAL.Interfaces;
using Google.Apis.Util;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using System.Numerics;
using static Org.BouncyCastle.Crypto.Engines.SM2Engine;

namespace Emaily.BLL.Services
{
    public class TemplateService(IUnitOfWork uow, IAttachmentManager attachmentManager, IUserLockService userLock) : ITemplateService
    {
        private readonly IUnitOfWork _uow = uow;
        private readonly IAttachmentManager _am = attachmentManager;
        private readonly IUserLockService _userLock = userLock;

        public async Task<Result<IEnumerable<TemplateDto>>> GetProjectTemplatesAsync(string projectId)
        {
            var templates = await _uow.Templates.SelectWhereAsync(selector: t => new TemplateDto
            {
                Id = t.Id,
                ProjectId = t.ProjectId,
                Name = t.Name,
                Subject = t.Subject,
                IsActive = t.IsActive,
                IsLocked = t.IsLocked,
            },
            criteria: t => t.ProjectId == projectId && !t.IsDeleted);

            return Result<IEnumerable<TemplateDto>>.Success(templates);
        }

        public async Task<Result<TemplateDetailsDto>> GetTemplateDetailsAsync(string templateId)
        {
            var template = await _uow.Templates.FindAsync(t => t.Id == templateId, includes: t => t.Include(x => x.TemplateAttachments));
            if (template == null) return Result<TemplateDetailsDto>.Failure("Template not found.", StatusCodes.Status404NotFound);

            return Result<TemplateDetailsDto>.Success(MapToDetailsDto(template));
        }

        public async Task<Result<TemplateDetailsDto>> CreateTemplateAsync(string projectId, CreateTemplateDto dto)
        {
            if (dto.EnableAppCheck == true && string.IsNullOrWhiteSpace(dto.Issuer) && string.IsNullOrWhiteSpace(dto.AppCheckSecret))
                return Result<TemplateDetailsDto>.Failure("App Check needs an Issuer (RS256/Firebase) or a secret (HS256).", StatusCodes.Status400BadRequest);

            var project = await _uow.Projects.FindAsync(p => p.Id == projectId && !p.IsDeleted);
            if (project == null) return Result<TemplateDetailsDto>.Failure("Project not found or access denied.", StatusCodes.Status403Forbidden);
            if (project.IsLocked)
                return Result<TemplateDetailsDto>.Failure("This project is locked due to plan limits. Please upgrade your plan to unlock it.", StatusCodes.Status403Forbidden);
            if (!HtmlSecurityValidator.IsHtmlSafeIgnoreExpressions(dto.ContentHtml))
                return Result<TemplateDetailsDto>.Failure("The HTML content contains unsafe elements or attributes.", StatusCodes.Status403Forbidden);
           
            return await _userLock.ExecuteAsync(project.UserId, async () =>
            {
                var subscriptions = await _uow.Subscriptions.FindAllAsync(s => s.UserId == project.UserId
                    && s.Status == Subscription.Statuses.Active && s.EndDate > DateTime.UtcNow);
                var activeSubscription = subscriptions.OrderByDescending(s => s.CreatedAt).FirstOrDefault();
                if (activeSubscription == null)
                    return Result<TemplateDetailsDto>.Failure("No active subscription found.", StatusCodes.Status403Forbidden);
                var plan = await _uow.Plans.FindAsync(p => p.Id == activeSubscription.PlanId);
                if (plan == null)
                    return Result<TemplateDetailsDto>.Failure("Plan not found.", StatusCodes.Status403Forbidden);
                var currentTemplates = await _uow.Templates.CountAsync(t => t.ProjectId == projectId && !t.IsDeleted);
                if (currentTemplates >= plan.MaxTemplates)
                    return Result<TemplateDetailsDto>.Failure($"You have reached the max templates limit ({plan.MaxTemplates}) for this project.", StatusCodes.Status403Forbidden);
                // C3 FIX: the service must belong to the SAME user as the project, and not be deleted.
                if (!string.IsNullOrEmpty(dto.ServiceId))
                {
                    var ok = await _uow.Services.CountAsync(s => s.Id == dto.ServiceId && s.UserId == project.UserId && !s.IsDeleted) > 0;
                    if (!ok) return Result<TemplateDetailsDto>.Failure("Service not found or access denied.",StatusCodes.Status403Forbidden);
                }
                // The auto-reply template must be in the same project.
                if (dto.EnableAutoReply == true && !string.IsNullOrEmpty(dto.AutoReplyTemplateId))
                {
                    var ok = await _uow.Templates.CountAsync(t => t.Id == dto.AutoReplyTemplateId && t.ProjectId == projectId && !t.IsDeleted) > 0;
                    if (!ok) return Result<TemplateDetailsDto>.Failure("Auto-reply template must belong to the same project.", StatusCodes.Status400BadRequest);
                }
                var template = new Template
                {
                    Id = "t_" + Guid.NewGuid().ToString("N"),
                    ProjectId = projectId,
                    ServiceId = string.IsNullOrEmpty(dto.ServiceId) ? null : dto.ServiceId,
                    Name = dto.Name,
                    Subject = dto.Subject,
                    ContentHtml = dto.ContentHtml,
                    DoSaveInHistory = dto.DoSaveInHistory,
                    EnableRecaptchaV2 = dto.EnableRecaptchaV2,
                    RecaptchaSecretKey = dto.EnableRecaptchaV2 == true ? dto.RecaptchaSecretKey : null,
                    EnableAppCheck = dto.EnableAppCheck,
                    Issuer = dto.EnableAppCheck == true ? dto.Issuer : null,
                    AppCheckSecret = dto.EnableAppCheck == true ? dto.AppCheckSecret : null,
                    ToEmail = dto.ToEmail,
                    ToName = dto.ToName,                      
                    ReplyTo = dto.ReplyTo,
                    Bcc = dto.Bcc,
                    Cc = dto.Cc,
                    EnableAutoReply = dto.EnableAutoReply,
                    AutoReplyTemplateId = dto.EnableAutoReply == true ? dto.AutoReplyTemplateId : null,
                    CreatedAt = DateTime.UtcNow,
                    IsActive = true,
                    IsDeleted = false
                };
                await _uow.Templates.AddAsync(template);
                await _uow.CompleteAsync();
                return Result<TemplateDetailsDto>.Success(MapToDetailsDto(template));
            });
        }

        public async Task<Result<TemplateDetailsDto>> UpdateTemplateAsync(Guid projectOwner, string templateId, UpdateTemplateDto dto)
        {
            var template = await _uow.Templates.FindAsync(t => t.Id == templateId && !t.IsDeleted);
            if (template == null) return Result<TemplateDetailsDto>.Failure("Template not found.", StatusCodes.Status404NotFound);

            bool hasStoredAppCheck = !string.IsNullOrWhiteSpace(template.AppCheckSecret) || !string.IsNullOrWhiteSpace(template.Issuer);
            if (dto.EnableAppCheck == true && string.IsNullOrWhiteSpace(dto.Issuer) && string.IsNullOrWhiteSpace(dto.AppCheckSecret) && !hasStoredAppCheck)
                return Result<TemplateDetailsDto>.Failure("App Check needs an Issuer (RS256/Firebase) or a secret (HS256).", StatusCodes.Status400BadRequest);

            if (template.IsLocked)
                return Result<TemplateDetailsDto>.Failure("This template is locked due to plan limits. Please upgrade your plan to unlock it.", StatusCodes.Status403Forbidden);

            if (!string.IsNullOrEmpty(dto.ServiceId))
            {
                var ok = await _uow.Services.CountAsync(s => s.Id == dto.ServiceId && s.UserId == projectOwner && !s.IsDeleted) > 0;
                if (!ok) return Result<TemplateDetailsDto>.Failure("Service not found or access denied.", StatusCodes.Status403Forbidden);
            }
            else
            {
                dto.ServiceId = null; // Clear the service ID if it's empty or null
            }

            if (dto.EnableAutoReply == true && !string.IsNullOrEmpty(dto.AutoReplyTemplateId))
            {
                var ok = await _uow.Templates.CountAsync(t => t.Id == dto.AutoReplyTemplateId && t.ProjectId == template.ProjectId
                                                              && t.Id != template.Id && !t.IsDeleted) > 0;
                if (!ok) return Result<TemplateDetailsDto>.Failure("Auto-reply template must be another template of the same project.", StatusCodes.Status400BadRequest);
            }

            if (!HtmlSecurityValidator.IsHtmlSafeIgnoreExpressions(dto.ContentHtml))
                return Result<TemplateDetailsDto>.Failure("The HTML content contains unsafe elements or attributes.", StatusCodes.Status403Forbidden);

            if (!dto.EnableRecaptchaV2)
                template.RecaptchaSecretKey = null;
            else if (!string.IsNullOrWhiteSpace(dto.RecaptchaSecretKey))
                template.RecaptchaSecretKey = dto.RecaptchaSecretKey;

            if (!dto.EnableAppCheck)
                template.AppCheckSecret = null;
            else if (!string.IsNullOrWhiteSpace(dto.AppCheckSecret))
                template.AppCheckSecret = dto.AppCheckSecret;

            template.ServiceId = dto.ServiceId;
            template.Name = dto.Name;
            template.Subject = dto.Subject;
            template.ContentHtml = dto.ContentHtml;
            template.DoSaveInHistory = dto.DoSaveInHistory;
            template.EnableRecaptchaV2 = dto.EnableRecaptchaV2;
            template.EnableAppCheck = dto.EnableAppCheck;
            template.Issuer = !dto.EnableAppCheck ? null : string.IsNullOrWhiteSpace(dto.Issuer) ? (string.IsNullOrWhiteSpace(dto.AppCheckSecret) ? template.Issuer : null) : dto.Issuer.Trim();
            template.ToEmail = dto.ToEmail;
            template.ToName = dto.ToName;
            template.ReplyTo = dto.ReplyTo;
            template.Bcc = dto.Bcc;
            template.Cc = dto.Cc;
            template.EnableAutoReply = dto.EnableAutoReply;
            template.AutoReplyTemplateId = dto.EnableAutoReply == true ? dto.AutoReplyTemplateId : null;

            _uow.Templates.Update(template);
            await _uow.CompleteAsync();

            return Result<TemplateDetailsDto>.Success(MapToDetailsDto(template));   
        }

        public async Task<Result<TemplateAttachmentDto>> AddAttachmentAsync(Guid userId, string templateId, IFormFile file)
        {
            var template = await _uow.Templates.FindAsync(t => t.Id == templateId && !t.IsDeleted);
            if (template == null) return Result<TemplateAttachmentDto>.Failure("Template not found.", StatusCodes.Status404NotFound);

            if (template.IsLocked)
                return Result<TemplateAttachmentDto>.Failure("This template is locked due to plan limits. Please upgrade your plan to unlock it.", StatusCodes.Status403Forbidden);

            // التحقق من باقة المستخدم لعدد المرفقات
            var subscriptions = await _uow.Subscriptions.FindAllAsync(s => s.UserId == userId && s.Status == Subscription.Statuses.Active && s.EndDate > DateTime.UtcNow);
            var activeSub = subscriptions.OrderByDescending(s => s.CreatedAt).FirstOrDefault();
            if (activeSub == null)
                return Result<TemplateAttachmentDto>.Failure("No active subscription found.", StatusCodes.Status403Forbidden);
            var plan = await _uow.Plans.FindAsync(p => p.Id == activeSub.PlanId);
            if (plan == null)
                return Result<TemplateAttachmentDto>.Failure("Plan not found.", StatusCodes.Status403Forbidden);

            var currentAttachments = await _uow.TemplateAttachments.FindAllAsync(a => a.TemplateId == templateId);
            if (currentAttachments.Count() >= plan.MaxAttachmentsPerTemplate)
                return Result<TemplateAttachmentDto>.Failure($"You have reached the max attachments limit ({plan.MaxAttachmentsPerTemplate}) for this template.", StatusCodes.Status403Forbidden);


            string? url = _am.Add(file, AttachmentManager.AttachmentSource.Template);   // slow part, no lock
            if (url == null)
                return Result<TemplateAttachmentDto>.Failure("Failed to upload the attachment. Please ensure the file is valid and try again.", StatusCodes.Status400BadRequest);

            var attachment = new TemplateAttachment
            {
                Id = Guid.NewGuid(),
                TemplateId = templateId,
                FileName = Path.GetFileName(file.FileName),     // strip any path the client sent
                FileUrl = url,
                FileSizeInBytes = file.Length
            };

            var limitReached = await _userLock.ExecuteAsync(userId, async () =>
            {
                var count = await _uow.TemplateAttachments.CountAsync(a => a.TemplateId == templateId);   // authoritative count
                if (count >= plan.MaxAttachmentsPerTemplate) return true;
                await _uow.TemplateAttachments.AddAsync(attachment);
                await _uow.CompleteAsync();
                return false;
            });

            if (limitReached)
            {
                _am.Delete(url, AttachmentManager.AttachmentSource.Template);     // remove the orphan blob
                return Result<TemplateAttachmentDto>.Failure($"You have reached the max attachments limit ({plan.MaxAttachmentsPerTemplate}) for this template.", StatusCodes.Status403Forbidden);
            }

            return Result<TemplateAttachmentDto>.Success(
            new TemplateAttachmentDto
            {
                Id = attachment.Id.ToString(),
                FileName = attachment.FileName,
                FileUrl = _am.GetReadUrl(attachment.FileUrl),   // رابط مؤقت، الرابط الدائم بيفضل في قاعدة البيانات
                FileSizeInBytes = attachment.FileSizeInBytes
            });
        }

        public async Task<bool> ToggleStatusAsync(string templateId, bool isActive)
        {
            var template = await _uow.Templates.FindAsync(t => t.Id == templateId && !t.IsDeleted);
            if (template == null) return false;

            template.IsActive = isActive;
            _uow.Templates.Update(template);
            await _uow.CompleteAsync();
            return true;
        }

        public async Task<bool> DeleteTemplateAsync(string templateId)
        {
            var template = await _uow.Templates.FindAsync(t => t.Id == templateId && !t.IsDeleted, includes: t => t.Include(x => x.TemplateAttachments));
            if (template == null) return false;

            template.IsDeleted = true;
            template.IsActive = false;

            foreach (var attachment in template.TemplateAttachments)
            {
                // حذف الملف الفيزيائي من السيرفر
                _am.Delete(attachment.FileUrl, AttachmentManager.AttachmentSource.Template);
                _uow.TemplateAttachments.Delete(attachment);
            }

            _uow.Templates.Update(template);
            await _uow.CompleteAsync();
            return true;
        }

        public async Task<bool> DeleteAttachmentAsync(string attachmentId)
        {
            if (!Guid.TryParse(attachmentId, out var parsedId)) return false;

            var attachment = await _uow.TemplateAttachments.FindAsync(a => a.Id == parsedId);
            if (attachment == null) return false;

            // حذف الملف الفيزيائي من السيرفر
            _am.Delete(attachment.FileUrl, AttachmentManager.AttachmentSource.Template);

            _uow.TemplateAttachments.Delete(attachment);
            await _uow.CompleteAsync();
            return true;
        }

        public async Task<Result<bool>> UnlockTemplateAsync(string templateId)
        {
            var template = await _uow.Templates.FindAsync(t => t.Id == templateId && !t.IsDeleted);
            if (template == null)
                return Result<bool>.Failure("Template not found.", StatusCodes.Status404NotFound);
            if (!template.IsLocked)
                return Result<bool>.Success(true);
            var project = await _uow.Projects.FindAsync(p => p.Id == template.ProjectId && !p.IsDeleted && !p.IsLocked);
            if (project == null)
                return Result<bool>.Failure("Access denied or project is locked.", StatusCodes.Status403Forbidden);
            return await _userLock.ExecuteAsync(project.UserId, async () =>
            {
                var max = (await _uow.Subscriptions.SelectWhereAsync(
                    selector: s => s.Plan.MaxTemplates,
                    criteria: s => s.UserId == project.UserId && s.Status == Subscription.Statuses.Active &&s.EndDate > DateTime.UtcNow,
                    includes: q => q.Include(s => s.Plan))).FirstOrDefault();
                var unlocked = await _uow.Templates.CountAsync(t => t.ProjectId == project.Id && !t.IsLocked &&!t.IsDeleted);
                if (unlocked >= max)
                    return Result<bool>.Failure($"You have reached the maximum number of unlocked templates allowed for your current plan({ max}). Please upgrade your plan to unlock more templates.", StatusCodes.Status403Forbidden);
                var fresh = await _uow.Templates.FindAsync(t => t.Id == templateId);
                if (fresh == null) return Result<bool>.Failure("Template not found.", StatusCodes.Status404NotFound);
                fresh.IsLocked = false;
                _uow.Templates.Update(fresh);
                await _uow.CompleteAsync();
                return Result<bool>.Success(true);
            });
        }

        private TemplateDetailsDto MapToDetailsDto(Template t)
        {
            return new TemplateDetailsDto
            {
                Id = t.Id,
                ProjectId = t.ProjectId,
                ServiceId = t.ServiceId,
                Name = t.Name,
                Subject = t.Subject,
                ContentHtml = t.ContentHtml,
                DoSaveInHistory = t.DoSaveInHistory,
                EnableRecaptchaV2 = t.EnableRecaptchaV2,
                EnableAppCheck = t.EnableAppCheck,
                Issuer = t.Issuer,
                HasRecaptchaSecret = !string.IsNullOrEmpty(t.RecaptchaSecretKey),
                HasAppCheckSecret = !string.IsNullOrEmpty(t.AppCheckSecret),
                ToEmail = t.ToEmail,
                ToName = t.ToName,
                ReplyTo = t.ReplyTo,
                Bcc = t.Bcc,
                Cc = t.Cc,
                EnableAutoReply = t.EnableAutoReply,
                AutoReplyTemplateId = t.AutoReplyTemplateId,
                IsActive = t.IsActive,
                IsLocked = t.IsLocked,
                Attachments = t.TemplateAttachments?.Select(a => new TemplateAttachmentDto
                {
                    Id = a.Id.ToString(),
                    FileName = a.FileName,
                    FileUrl = _am.GetReadUrl(a.FileUrl),   // رابط مؤقت، الرابط الدائم بيفضل في قاعدة البيانات
                    FileSizeInBytes = a.FileSizeInBytes
                }).ToList() ?? []
            };
        }
    }
}