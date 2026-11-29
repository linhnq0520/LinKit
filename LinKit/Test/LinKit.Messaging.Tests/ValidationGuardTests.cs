using LinKit.Core.Results;
using LinKit.Core.Validation;
using Xunit;

namespace LinKit.Messaging.Tests;

public sealed class ValidationGuardTests
{
    [Fact]
    public void InvalidFactories_RejectNullValidationCollections()
    {
        IEnumerable<ValidationError> errors = null!;

        Assert.Throws<ArgumentNullException>(() => Result.Invalid(errors));
        Assert.Throws<ArgumentNullException>(() => Result<Guid>.Invalid(errors));
        Assert.Throws<ArgumentNullException>(() => new ValidationException(errors));
    }

    [Fact]
    public void SingleValidationFailureFactories_RejectNullArguments()
    {
        Assert.Throws<ArgumentNullException>(() => Result.Invalid((string)null!, "message"));
        Assert.Throws<ArgumentNullException>(() => Result.Invalid("property", null!));
        Assert.Throws<ArgumentNullException>(() => new ValidationException(null!, "message"));
        Assert.Throws<ArgumentNullException>(() => new ValidationException("property", null!));
    }
}
