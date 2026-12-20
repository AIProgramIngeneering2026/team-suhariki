sealed class ApiError(int status,string code,string message,string? field=null,object? details=null) : Exception(message)
{
    public int Status => status;
    public string Code => code;
    public string? Field => field;
    public object? Details => details;
    public static ApiError Missing() => new(404,"booking_not_found","Бронь не найдена");
    public static ApiError Invalid(string field,string problem="wrong_format") => new(400,"invalid_params","Проверьте поле " + field,
        field,new { violations=new[] { new { field,problem } } });
}

internal static class BookingHttp
{
    public static Guid User(HttpContext c) => Guid.Parse(c.User.FindFirst("sub")!.Value);
    public static bool Manages(HttpContext c,Guid resource) => c.User.FindAll("managed_resource").Any(x=>Guid.TryParse(x.Value,out var id)&&id==resource);
    public static Guid Id(string value,string field) => Guid.TryParseExact(value,"D",out var id)?id:throw ApiError.Invalid(field);
    public static async Task<byte[]> Body(HttpContext c)
    {
        const int max=16384;
        if(c.Request.ContentLength>max) throw new ApiError(413,"payload_too_large","Тело превышает 16 КБ");
        var bytes=new byte[max+1];
        var length=await c.Request.Body.ReadAtLeastAsync(bytes,bytes.Length,false,c.RequestAborted);
        if(length>max) throw new ApiError(413,"payload_too_large","Тело превышает 16 КБ");
        return bytes[..length];
    }
}
