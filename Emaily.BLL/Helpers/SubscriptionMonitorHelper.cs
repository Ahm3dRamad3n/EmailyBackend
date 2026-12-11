using Emaily.BLL.Helpers.Interfaces;
using Emaily.BLL.Helpers.Services;
using Emaily.DAL.Entities;
using Emaily.DAL.Interfaces;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Emaily.BLL.Helpers
{
    public class SubscriptionMonitorHelper(IServiceProvider serviceProvider, IConfiguration configuration)
    {
        private readonly IServiceProvider _serviceProvider = serviceProvider;
        private readonly string _frontendUrl = configuration["ClientUrl"] ?? throw new InvalidOperationException("ClientUrl environment variable is not set.");
        private string frontendBillingUrl => _frontendUrl + "/dashboard/billing";
        
        public async Task ExecuteAsync()
        {
            // 1. تسجيل الإقلاع باستخدام نطاق (Scope) مؤقت وسريع
            using (var Scope = _serviceProvider.CreateScope())
            {
                var logger = Scope.ServiceProvider.GetRequiredService<ILoggerService>();
                logger.LogInfo(new DTOs.Log(Guid.Empty, "SubscriptionMonitorService started."));

                var uow = Scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var emailService = Scope.ServiceProvider.GetRequiredService<IEmailSenderService>();
                var errorLogger = Scope.ServiceProvider.GetRequiredService<ILoggerService>();
                var planManager = Scope.ServiceProvider.GetRequiredService<IPlanManager>();

                var freePlan = await uow.Plans.FindAsync(p => p.MonthlyPrice == 0 && p.IsActive);
                if (freePlan == null)
                {
                    logger.LogCritical(new DTOs.Log(Guid.Empty, "Free plan not found in the database. Please ensure a Free plan exists."));
                    return;
                }
                
                await ProcessThreeDaysReminders(uow, emailService, errorLogger);
                await ProcessExpiredSubscriptions(uow, emailService, errorLogger, planManager, freePlan);
                await ProcessRenewFreeSubscriptions(uow, emailService, errorLogger, freePlan);
            }
        }

        // =================================================================================
        // 1. هندلة إشعارات الـ 3 أيام قبل الانتهاء للخطط المدفوعة
        // =================================================================================
        private async Task ProcessThreeDaysReminders(IUnitOfWork uow, IEmailSenderService emailService, ILoggerService errorLogger)
        {
            var targetDate = DateTime.UtcNow.AddDays(3).Date;

            // جلب الاشتراكات الفعالة التي تنتهي بعد 3 أيام تحديداً، والتابعة لخطط غير مجانية
            var upcomingExpirations = await uow.Subscriptions.FindAllAsync(s =>
                s.Status == Subscription.Statuses.Active &&
                s.EndDate.Date == targetDate &&
                s.Plan.MonthlyPrice > 0, // افتراض أن الخطط المدفوعة سعرها أكبر من صفر
                includes: s => s.Include(u => u.User).Include(p => p.Plan));

            foreach (var sub in upcomingExpirations)
            {
                string fullHtmlEmail = EmailTemplateBuilder.GenerateSubscriptionExpiringTemplate(
                    sub.User.FullName,
                    sub.Plan.Name,
                    sub.EndDate,
                    frontendBillingUrl
                );

                var response = await emailService.SendWithSystemAsync(sub.User.FullName, sub.User.DevNotificationEmail, "System Alert: Your subscription expires in 3 days", fullHtmlEmail, CancellationToken.None, null);
                if (!response.Success)
                {
                    errorLogger.LogError(new DTOs.Log(sub.User.Id, $"Failed to send subscription expiration reminder email: {response.ErrorMessage}"));
                }
            }
        }

        // =================================================================================
        // 2. هندلة انتهاء الخطة، إرسال الإيميل بالخسائر، والتحويل للخطة المجانية
        // =================================================================================
        private async Task ProcessExpiredSubscriptions(IUnitOfWork uow, IEmailSenderService emailService, ILoggerService errorLogger, IPlanManager planManager, Plan freePlan)
        {
            var today = DateTime.UtcNow;

            // جلب الاشتراكات الفعالة التي انتهى وقتها
            var expiredSubscriptions = await uow.Subscriptions.FindAllAsync(s =>
                s.Status == Subscription.Statuses.Active &&
                s.EndDate <= today &&
                s.Plan.MonthlyPrice > 0,
                includes: s => s.Include(u => u.User).Include(p => p.Plan));

            if (!expiredSubscriptions.Any()) return;

            foreach (var sub in expiredSubscriptions)
            {
                var user = sub.User;
                int overageEmails = user.OverageEmails; // عدد الإيميلات التي تم إرسالها بعد انتهاء الاشتراك

                string fullHtmlEmail = EmailTemplateBuilder.GenerateSubscriptionDowngradedTemplate(
                    sub.User.FullName,
                    sub.Plan.Name,
                    overageEmails, 
                    frontendBillingUrl
                );

                var response = await emailService.SendWithSystemAsync(sub.User.FullName, sub.User.DevNotificationEmail, "Notice: Account downgraded to Free plan", fullHtmlEmail, CancellationToken.None, null);
                if (!response.Success)
                {
                    errorLogger.LogError(new DTOs.Log(sub.User.Id, $"Failed to send subscription downgrade email: {response.ErrorMessage}"));
                }

                sub.Status = Subscription.Statuses.Expired;
                sub.RevokeAt = DateTime.UtcNow;

                // 🚀 الحل السحري: فك ارتباط الكيانات عشان Update ما تضربش تصادم
                sub.Plan = null!;
                sub.User = null!;

                uow.Subscriptions.Update(sub);

                // إنشاء اشتراك جديد بالخطة المجانية
                var newFreeSubscription = new Subscription
                {
                    Id = Guid.NewGuid(),
                    UserId = sub.UserId,
                    PlanId = freePlan.Id,
                    Status = Subscription.Statuses.Active,
                    StartDate = DateTime.UtcNow,
                    EndDate = DateTime.UtcNow.AddMonths(1), // تجديد شهري للخطة المجانية
                    CreatedAt = DateTime.UtcNow
                };

                await uow.Subscriptions.AddAsync(newFreeSubscription);

                user.RemainingQuota = freePlan.MaxEmailsPerMonth;
                user.OverageEmails = 0; // إعادة تعيين عدد الإيميلات الزائدة
                uow.Users.Update(user);

                await planManager.ApplyPlanLimitsAsync(user.Id, freePlan);
            }

            // حفظ كل التعديلات في قاعدة البيانات دفعة واحدة
            await uow.CompleteAsync();
        }

        // =================================================================================
        // 3. هندلة تجديد الاشتراكات المجانية
        // =================================================================================
        private async Task ProcessRenewFreeSubscriptions(IUnitOfWork uow, IEmailSenderService emailService, ILoggerService errorLogger, Plan freePlan)
        {
            var today = DateTime.UtcNow;
            // جلب الاشتراكات المجانية التي انتهت
            var expiredFreeSubscriptions = await uow.Subscriptions.FindAllAsync(s =>
                s.Status == Subscription.Statuses.Active &&
                s.EndDate <= today &&
                s.Plan.MonthlyPrice == 0,
                includes: s => s.Include(u => u.User).Include(p => p.Plan));

            foreach (var sub in expiredFreeSubscriptions)
            {
                sub.EndDate = today.AddMonths(1); // تجديد الاشتراك لمدة شهر آخر
                uow.Subscriptions.Update(sub);
                // إعادة تعيين الحصة المتبقية للمستخدم بناءً على الخطة المجانية
                var user = sub.User;

                if (user.OverageEmails > 0)
                {
                    string fullHtmlEmail = EmailTemplateBuilder.GenerateNotifyOverageEmailsTemplate(
                    sub.User.FullName,
                    sub.Plan.Name,
                    user.OverageEmails,
                    frontendBillingUrl
                    );

                    var response = await emailService.SendWithSystemAsync(sub.User.FullName, sub.User.DevNotificationEmail, "Notice: Upgrade your plan to avoid email sending limits", fullHtmlEmail, CancellationToken.None, null);
                    if (!response.Success)
                    {
                        errorLogger.LogError(new DTOs.Log(sub.User.Id, $"Failed to send overage notification email: {response.ErrorMessage}"));
                    }
                }

                user.RemainingQuota = freePlan.MaxEmailsPerMonth;
                user.OverageEmails = 0; // إعادة تعيين عدد الإيميلات الزائدة
                uow.Users.Update(user);
            }
            // حفظ كل التعديلات في قاعدة البيانات دفعة واحدة
            await uow.CompleteAsync();
        }
      
    }
}