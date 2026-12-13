using System;
using System.ComponentModel.DataAnnotations;

namespace Emaily.BLL.Attributes
{
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
    public class RequiredTextAttribute : ValidationAttribute
    {
        private string[]? _allowedValues = null;

        public RequiredTextAttribute(params string[]? allowedValues)
        {
            _allowedValues = allowedValues;
        }

        protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
        {
            if (value is not string stringValue || string.IsNullOrWhiteSpace(stringValue))
            {
                return new ValidationResult("The field is required.");
            }

            if (_allowedValues != null && _allowedValues.Length > 0)
            {
                if (!_allowedValues.Contains(stringValue))
                {
                    return new ValidationResult("The value is not allowed.");
                }
            }

            if (stringValue.Contains('\r') || stringValue.Contains('\n'))
                return new ValidationResult("The value cannot contain line breaks.");

            return ValidationResult.Success;
        }
    }
}