using Emaily.BLL.DTOs;
using Emaily.BLL.DTOs.Service;
using Emaily.BLL.Helpers.Interfaces;
using Emaily.BLL.Interfaces;
using Emaily.DAL.Entities;
using Emaily.DAL.Interfaces;
using Google.Apis.Util;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using static QuestPDF.Helpers.Colors;

namespace Emaily.BLL.Services
{
    public class ServiceManager(IUnitOfWork uow, IEncryptionHelper encryptionHelper, IUserLockService userLock) : IServiceManager
    {
        private readonly IUnitOfWork _uow = uow;
        private readonly IEncryptionHelper _encryptionHelper = encryptionHelper;
        private readonly IUserLockService _userLock = userLock;

        public async Task<Result<IEnumerable<ServiceDto>>> GetAllServicesAsync(Guid userId)
        {
            var services = await _uow.Services.FindAllAsync(
                s => s.UserId == userId && !s.IsDeleted,
                includes: s => s.Include(s => s.ServiceApiKey)
                     .Include(s => s.ServiceOauth)
                     .Include(s => s.ServiceAppPassword)
            );

            return Result < IEnumerable < ServiceDto > >.Success(services.Select(s => new ServiceDto
            {
                Id = s.Id,
                ProviderType = s.ProviderType,
                FromEmail = s.FromEmail,
                FromName = s.FromName,

                ServiceApiKey = s.ServiceApiKey != null ? new ServiceApiKeyDto
                {
                    ProviderName = s.ServiceApiKey.ProviderName,
                    SecretApiKey = null,
                    HasKey = !string.IsNullOrEmpty(s.ServiceApiKey.SecretApiKey)
                } : null,

                ServiceOauth = s.ServiceOauth != null ? new ServiceOauthDto
                {
                    OauthProvider = s.ServiceOauth.OauthProvider,
                    TokenExpiry = s.ServiceOauth.TokenExpiry,
                    IsOAuthConnected = !string.IsNullOrEmpty(s.ServiceOauth.AccessToken) && !string.IsNullOrEmpty(s.ServiceOauth.RefreshToken)
                } : null,

                ServiceAppPassword = s.ServiceAppPassword != null ? new ServiceAppPasswordDto
                {
                    SmtpHost = s.ServiceAppPassword.SmtpHost,
                    SmtpPort = s.ServiceAppPassword.SmtpPort,
                    Username = s.ServiceAppPassword.Username,
                    Password = null,
                    HasPassword = !string.IsNullOrEmpty(s.ServiceAppPassword.EncryptedPassword)
                } : null,

                IsActive = s.IsActive,
                IsLocked = s.IsLocked
            }));
        }

        public async Task<Result<IEnumerable<ServiceDto>>> GetProjectServicesAsync(string projectId)
        {
            var servicesIds = await _uow.ProjectServices.SelectWhereAsync(selector: ps => ps.ServiceId, criteria: ps => ps.ProjectId == projectId);

            var services = await _uow.Services.FindAllAsync(s => servicesIds.Contains(s.Id) && !s.IsDeleted);

            return Result<IEnumerable<ServiceDto>>.Success(
            services.Select(s => new ServiceDto
            {
                Id = s.Id,
                ProviderType = s.ProviderType,
                FromEmail = s.FromEmail,
                FromName = s.FromName,
                IsActive = s.IsActive,
                IsLocked = s.IsLocked,
            }));
        }

        public async Task<Result<ServiceDto>> AddServiceAsync(Guid userId, CreateServiceDto dto)
        {
            if (dto.ProviderType == Service.ProviderTypes.OAuth)
                return Result<ServiceDto>.Failure("Use the OAuth flow to add an OAuth service.", StatusCodes.Status400BadRequest);

            Service service = null!;
            var error = await _userLock.ExecuteAsync(userId, async () =>
            {
                var subscriptions = await _uow.Subscriptions.FindAllAsync(s => s.UserId == userId
                    && s.Status == Subscription.Statuses.Active && s.EndDate > DateTime.UtcNow);
                var activeSubscription = subscriptions.OrderByDescending(s => s.CreatedAt).FirstOrDefault();
                if (activeSubscription == null)
                    return Result<ServiceDto>.Failure("No active subscription found. Please subscribe to a plan to add a service.", StatusCodes.Status403Forbidden);
                var plan = await _uow.Plans.FindAsync(p => p.Id == activeSubscription.PlanId);
                if (plan == null)
                    return Result<ServiceDto>.Failure("Plan associated with the active subscription not found.", StatusCodes.Status404NotFound);
                var currentServicesCount = await _uow.Services.CountAsync(s => s.UserId == userId && !s.IsDeleted);
                if (currentServicesCount >= plan.MaxServices)
                    return Result<ServiceDto>.Failure($"Service limit reached for your current plan ({plan.Name}). Please upgrade your plan to add more services.", StatusCodes.Status403Forbidden);
                service = new Service
                {
                    Id = "s_" + Guid.NewGuid().ToString("N"),
                    UserId = userId,
                    ProviderType = dto.ProviderType,
                    FromEmail = dto.FromEmail,
                    FromName = dto.FromName,
                    IsActive = true,
                    IsDeleted = false
                };

                if (dto.ProviderType == Service.ProviderTypes.AppPassword)
                {
                    service.ServiceAppPassword = new ServiceAppPassword
                    {
                        SmtpHost = dto.ServiceAppPassword!.SmtpHost,
                        SmtpPort = dto.ServiceAppPassword.SmtpPort,
                        Username = dto.ServiceAppPassword.Username,
                        EncryptedPassword = _encryptionHelper.Encrypt(dto.ServiceAppPassword.Password)
                    };
                }
                else if (dto.ProviderType == Service.ProviderTypes.ApiKey)
                {
                    service.ServiceApiKey = new ServiceApiKey
                    {
                        ProviderName = dto.ServiceApiKey!.ProviderName,
                        SecretApiKey = _encryptionHelper.Encrypt(dto.ServiceApiKey.SecretApiKey)
                    };
                }
           
                await _uow.Services.AddAsync(service);
                await _uow.CompleteAsync();
                return (Result<ServiceDto>?)null;      // null = success, continue below
            });

            if (error != null) return error;

            return Result<ServiceDto>.Success(
            new ServiceDto
            {
                Id = service.Id,
                UserId = service.UserId.ToString(),
                ProviderType = service.ProviderType,
                FromEmail = service.FromEmail,
                FromName = service.FromName,
                IsActive = service.IsActive,
                IsLocked = service.IsLocked,

                ServiceApiKey = service.ServiceApiKey != null ? new ServiceApiKeyDto
                {
                    ProviderName = service.ServiceApiKey.ProviderName
                } : null,

                ServiceOauth = null,

                ServiceAppPassword = service.ServiceAppPassword != null ? new ServiceAppPasswordDto
                {
                    SmtpHost = service.ServiceAppPassword.SmtpHost,
                    SmtpPort = service.ServiceAppPassword.SmtpPort,
                    Username = service.ServiceAppPassword.Username
                } : null
            });
        }

        public async Task<Result<ServiceDto>> UpdateServiceAsync(string serviceId, UpdateServiceDto dto)    
        {
            var service = await _uow.Services.FindAsync(s => s.Id == serviceId,
                includes: s => s.Include(s => s.ServiceApiKey)
                     .Include(s => s.ServiceOauth)
                     .Include(s => s.ServiceAppPassword));
            if (service == null) return Result<ServiceDto>.Failure("Service not found or access denied.", StatusCodes.Status404NotFound);

            if (service.IsLocked)
                return Result<ServiceDto>.Failure("This service is locked due to plan downgrade. Please upgrade your plan to unlock it.", StatusCodes.Status403Forbidden);

            // تحديث البيانات 
            if (service.ProviderType == Service.ProviderTypes.AppPassword && service.ServiceAppPassword != null)
            {
                service.ServiceAppPassword.SmtpHost = dto.ServiceAppPassword?.SmtpHost ?? service.ServiceAppPassword.SmtpHost;
                service.ServiceAppPassword.SmtpPort = dto.ServiceAppPassword?.SmtpPort ?? service.ServiceAppPassword.SmtpPort;
                service.ServiceAppPassword.Username = dto.ServiceAppPassword?.Username ?? service.ServiceAppPassword.Username;
                if (!string.IsNullOrEmpty(dto.ServiceAppPassword?.Password))
                    service.ServiceAppPassword.EncryptedPassword = _encryptionHelper.Encrypt(dto.ServiceAppPassword.Password);
            }
            else if (service.ProviderType == Service.ProviderTypes.ApiKey && service.ServiceApiKey != null)
            {
                if (!string.IsNullOrEmpty(dto.ServiceApiKey?.SecretApiKey))
                    service.ServiceApiKey.SecretApiKey = _encryptionHelper.Encrypt(dto.ServiceApiKey.SecretApiKey);
            }

            if (service.ProviderType != Service.ProviderTypes.OAuth)
            {
                service.FromEmail = dto.FromEmail ?? service.FromEmail;
            }

            service.FromName = dto.FromName ?? service.FromName;

            _uow.Services.Update(service);
            await _uow.CompleteAsync();

            return Result<ServiceDto>.Success(
            new ServiceDto
            {
                Id = service.Id,
                UserId = service.UserId.ToString(),
                ProviderType = service.ProviderType,
                FromEmail = service.FromEmail,
                FromName = service.FromName,
                IsActive = service.IsActive,

                ServiceApiKey = service.ServiceApiKey != null ? new ServiceApiKeyDto
                {
                    ProviderName = service.ServiceApiKey.ProviderName
                } : null,

                ServiceOauth = service.ServiceOauth != null ? new ServiceOauthDto
                {
                    OauthProvider = service.ServiceOauth.OauthProvider,
                    TokenExpiry = service.ServiceOauth.TokenExpiry,
                    IsOAuthConnected = !string.IsNullOrEmpty(service.ServiceOauth.AccessToken) && !string.IsNullOrEmpty(service.ServiceOauth.RefreshToken)
                } : null,

                ServiceAppPassword = service.ServiceAppPassword != null ? new ServiceAppPasswordDto
                {
                    SmtpHost = service.ServiceAppPassword.SmtpHost,
                    SmtpPort = service.ServiceAppPassword.SmtpPort,
                    Username = service.ServiceAppPassword.Username
                } : null
            });
        }

        public async Task<Result<ServiceDto>> SaveOAuthServiceAsync(Guid userId, OAuthServiceInput input)
        {
            if (input.Provider != ServiceOauth.OauthProviders.Google &&
                input.Provider != ServiceOauth.OauthProviders.Microsoft)
                return Result<ServiceDto>.Failure("Invalid OAuth provider.", StatusCodes.Status400BadRequest);

            if (string.IsNullOrEmpty(input.AccessToken) || string.IsNullOrEmpty(input.RefreshToken))
                return Result<ServiceDto>.Failure("The authorization is incomplete. Authorize the account again.", StatusCodes.Status400BadRequest);

            if (string.IsNullOrWhiteSpace(input.FromEmail) || !input.FromEmail.Contains('@'))
                return Result<ServiceDto>.Failure("The connected mailbox address is missing.", StatusCodes.Status400BadRequest);

            Service service = null!;

            var error = await _userLock.ExecuteAsync(userId, async () =>
            {
                // ============ نية Relink: خدمة موجودة، نفس المستخدم، نفس المزود، نفس الصندوق ============
                if (!string.IsNullOrEmpty(input.ServiceId))
                {
                    var existing = await _uow.Services.FindAsync(
                        s => s.Id == input.ServiceId && s.UserId == userId && !s.IsDeleted,
                        includes: s => s.Include(s => s.ServiceOauth));

                    if (existing == null || existing.ProviderType != Service.ProviderTypes.OAuth)
                        return Result<ServiceDto>.Failure("Service not found or access denied.", StatusCodes.Status404NotFound);

                    if (existing.ServiceOauth == null ||
                        !string.Equals(existing.ServiceOauth.OauthProvider, input.Provider, StringComparison.OrdinalIgnoreCase))
                        return Result<ServiceDto>.Failure(
                            "You cannot switch the OAuth provider of an existing service. Create a new service instead.",
                            StatusCodes.Status400BadRequest);

                    if (!string.Equals(existing.FromEmail, input.FromEmail, StringComparison.OrdinalIgnoreCase))
                        return Result<ServiceDto>.Failure(
                            $"This service is linked to {existing.FromEmail}. Create a new service to connect {input.FromEmail}.",
                            StatusCodes.Status400BadRequest);

                    // آخر موافقة ناجحة تكسب (الترتيب المتفق عليه)
                    existing.ServiceOauth.AccessToken = _encryptionHelper.Encrypt(input.AccessToken);
                    existing.ServiceOauth.RefreshToken = _encryptionHelper.Encrypt(input.RefreshToken);
                    existing.ServiceOauth.TokenExpiry = input.TokenExpiry ?? DateTime.UtcNow;

                    _uow.Services.Update(existing);
                    await _uow.CompleteAsync();
                    service = existing;
                    return (Result<ServiceDto>?)null;
                }

                // ============ نية Add: معرّف مولّد من السيرفر ============
                if (string.IsNullOrWhiteSpace(input.NewServiceId))
                    return Result<ServiceDto>.Failure("The authorization link is invalid. Start again from the app.", StatusCodes.Status400BadRequest);

                var already = await _uow.Services.FindAsync(
                    s => s.Id == input.NewServiceId,
                    includes: s => s.Include(s => s.ServiceOauth));

                if (already != null)
                {
                    if (already.UserId != userId)
                        return Result<ServiceDto>.Failure("Service not found or access denied.", StatusCodes.Status404NotFound);

                    service = already;
                    return (Result<ServiceDto>?)null;   // idempotent: مفيش إدخال جديد
                }

                // فحوصات الخطة — منقولة بالحرف من AddServiceAsync
                var subscriptions = await _uow.Subscriptions.FindAllAsync(s => s.UserId == userId
                    && s.Status == Subscription.Statuses.Active && s.EndDate > DateTime.UtcNow);
                var activeSubscription = subscriptions.OrderByDescending(s => s.CreatedAt).FirstOrDefault();
                if (activeSubscription == null)
                    return Result<ServiceDto>.Failure("No active subscription found. Please subscribe to a plan to add a service.", StatusCodes.Status403Forbidden);

                var plan = await _uow.Plans.FindAsync(p => p.Id == activeSubscription.PlanId);
                if (plan == null)
                    return Result<ServiceDto>.Failure("Plan associated with the active subscription not found.", StatusCodes.Status404NotFound);

                var currentServicesCount = await _uow.Services.CountAsync(s => s.UserId == userId && !s.IsDeleted);
                if (currentServicesCount >= plan.MaxServices)
                    return Result<ServiceDto>.Failure($"Service limit reached for your current plan ({plan.Name}). Please upgrade your plan to add more services.", StatusCodes.Status403Forbidden);

                service = new Service
                {
                    Id = input.NewServiceId,                 // المفتاح الأساسي، مولّد من /start
                    UserId = userId,
                    ProviderType = Service.ProviderTypes.OAuth,
                    FromEmail = input.FromEmail,
                    FromName = input.FromName ?? input.FromEmail.Split('@')[0],
                    IsActive = true,
                    IsDeleted = false,
                    ServiceOauth = new ServiceOauth
                    {
                        OauthProvider = input.Provider,
                        AccessToken = _encryptionHelper.Encrypt(input.AccessToken),
                        RefreshToken = _encryptionHelper.Encrypt(input.RefreshToken),
                        TokenExpiry = input.TokenExpiry ?? DateTime.UtcNow
                    }
                };

                await _uow.Services.AddAsync(service);
                await _uow.CompleteAsync();
                return (Result<ServiceDto>?)null;
            });

            if (error != null) return error;

            return Result<ServiceDto>.Success(
                new ServiceDto
                {
                    Id = service.Id,
                    UserId = service.UserId.ToString(),
                    ProviderType = service.ProviderType,
                    FromEmail = service.FromEmail,
                    FromName = service.FromName,
                    IsActive = service.IsActive,
                    IsLocked = service.IsLocked,
                    ServiceOauth = service.ServiceOauth != null ? new ServiceOauthDto
                    {
                        OauthProvider = service.ServiceOauth.OauthProvider,
                        TokenExpiry = service.ServiceOauth.TokenExpiry,
                        IsOAuthConnected = !string.IsNullOrEmpty(service.ServiceOauth.AccessToken) &&
                                           !string.IsNullOrEmpty(service.ServiceOauth.RefreshToken)
                    } : null
                });
        }

        public async Task<bool> DeleteServiceAsync(string serviceId)
        {
            var service = await _uow.Services.FindAsync(s => s.Id == serviceId, 
                includes: q => q.Include(s => s.ProjectServices)
                                .Include(s => s.ServiceApiKey)
                                .Include(s => s.ServiceOauth)
                                .Include(s => s.ServiceAppPassword)
                );
            if (service == null) return false;

            service.IsDeleted = true;
            service.IsActive = false;

            switch (service.ProviderType)
            {
                case Service.ProviderTypes.AppPassword:
                    if (service.ServiceAppPassword != null)
                    {
                        service.ServiceAppPassword.EncryptedPassword = "!";
                    }
                    break;
                case Service.ProviderTypes.ApiKey:
                    if (service.ServiceApiKey != null)
                    {
                        service.ServiceApiKey.SecretApiKey = "!";
                    }
                    break;
                case Service.ProviderTypes.OAuth:
                    if (service.ServiceOauth != null)
                    {
                        service.ServiceOauth.AccessToken = "!";
                        service.ServiceOauth.RefreshToken = "!";
                    }
                    break;
            }

            foreach (var projectService in service.ProjectServices)
            {
                _uow.ProjectServices.Delete(projectService);
            }

            _uow.Services.Update(service);
            await _uow.CompleteAsync();

            return true;
        }
       
        public async Task<bool> ToggleStatusAsync(string serviceId, bool isActive)
        {
            var service = await _uow.Services.FindAsync(s => s.Id == serviceId);
            if (service == null) return false;

            service.IsActive = isActive;
            _uow.Services.Update(service);
            await _uow.CompleteAsync();
            return true;
        }

        public async Task<Result<bool>> LinkServiceToProjectAsync(string serviceId, string projectId)
        {
            var existingLink = await _uow.ProjectServices.FindAsync(ps => ps.ServiceId == serviceId && ps.ProjectId == projectId);
            if (existingLink != null) return Result<bool>.Failure("Service is already linked to the project.", StatusCodes.Status400BadRequest);

            var projectService = new ProjectService
            {
                ProjectId = projectId,
                ServiceId = serviceId,
            };

            await _uow.ProjectServices.AddAsync(projectService);
            await _uow.CompleteAsync();
            return Result<bool>.Success(true);
        }

        public async Task<Result<bool>> UnlinkServiceFromProjectAsync(string serviceId, string projectId)
        {
            var existingLink = await _uow.ProjectServices.FindAsync(ps => ps.ServiceId == serviceId && ps.ProjectId == projectId);
            if (existingLink == null) return Result<bool>.Failure("Service is not linked to the project.", StatusCodes.Status400BadRequest);

            _uow.ProjectServices.Delete(existingLink);
            await _uow.CompleteAsync();
            return Result<bool>.Success(true);
        }

        public async Task<Result<bool>> UnlockServiceAsync(string serviceId)
        {
            var service = await _uow.Services.FindAsync(s => s.Id == serviceId && !s.IsDeleted);
            if (service == null)
                return Result<bool>.Failure("Service not found or access denied.", StatusCodes.Status404NotFound);
            if (!service.IsLocked)
                return Result<bool>.Success(true);

            return await _userLock.ExecuteAsync(service.UserId, async () =>
            {
                var max = (await _uow.Subscriptions.SelectWhereAsync(
                    selector: sub => sub.Plan.MaxServices,
                    criteria: sub => sub.UserId == service.UserId && sub.Status == Subscription.Statuses.Active && sub.EndDate > DateTime.UtcNow,
                    includes: q => q.Include(sub => sub.Plan))).FirstOrDefault();
                var unlocked = await _uow.Services.CountAsync(s => s.UserId == service.UserId && !s.IsLocked &&!s.IsDeleted);
                if (unlocked >= max)
                    return Result<bool>.Failure($"You have reached the maximum number of unlocked services allowed for your current plan({max}).Please upgrade your plan to unlock more services.", StatusCodes.Status403Forbidden);
                var fresh = await _uow.Services.FindAsync(s => s.Id == serviceId);
                if (fresh == null) return Result<bool>.Failure("Service not found.", StatusCodes.Status404NotFound);
                fresh.IsLocked = false;
                _uow.Services.Update(fresh);
                await _uow.CompleteAsync();
                return Result<bool>.Success(true);
            });
        }
    }
}