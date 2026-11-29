using ResourceBooking.Core.Errors;

namespace ResourceBooking.Core.Rules;

public sealed class UnknownOperationException(string operation)
    : DomainException("unknown_operation", "Неизвестная операция проверки")
{
    public string Operation { get; } = operation;
}
