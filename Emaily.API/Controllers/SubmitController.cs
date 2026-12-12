using Emaily.API.Extensions;
using Emaily.BLL.DTOs.Submission;
using Emaily.BLL.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System;
using System.Threading.Tasks;

namespace Emaily.API.Controllers
{
    [Route("api")]
    [ApiController]
    [EnableCors("AllowAllOrigins")]
    [AllowAnonymous]
    public class SubmitController(ISubmissionService submissionService) : ControllerBase
    {
        private readonly ISubmissionService _submissionService = submissionService;

        [HttpPost("submit/{PublicApiKey}")]
        [EnableRateLimiting("forSubmit")]
        [RequestSizeLimit(3 * 1024 * 1024)] // 3 MB
        public async Task<IActionResult> Submit(string PublicApiKey, [FromBody] SubmitDto dto)
        {
            var origin = HttpContext.GetOrigin();
            var response = await _submissionService.SubmitAsync(PublicApiKey, dto, origin);
            if (!response.IsSuccess) return StatusCode(response.ErrorCode, new { success = false, message = response.ErrorMessage });
            return Ok(new { message = "The email has been successfully queued.", status = "Success" });
        }

        [HttpPost("support")]
        [EnableRateLimiting("forSupport")]
        [RequestSizeLimit(5 * 1024 * 1024)] // 5 MB
        public async Task<IActionResult> Support([FromForm] SupportDto dto)
        {
            var origin = HttpContext.GetOrigin();
            if (string.IsNullOrEmpty(origin))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { success = false, message = "Origin header is missing." });
            }
            var response = await _submissionService.SubmitSupportAsync(dto, origin);
            if (!response.IsSuccess) return StatusCode(response.ErrorCode, new { success = false, message = response.ErrorMessage });
            return Ok(new { message = "Your support request has been successfully submitted.", status = "Success" });
        }
    }
}