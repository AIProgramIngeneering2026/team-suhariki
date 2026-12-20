using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ResourceBooking.Core.Bookings;
using ResourceBooking.Core.Storage;

static class BookingApi
{
    internal static readonly Guid Room = Guid.Parse("6f1c2a9e-1d3b-4a51-9a0e-2b7c5d8e9f10");
    static readonly Guid Equipment = Guid.Parse("6f1c2a9e-1d3b-4a51-9a0e-2b7c5d8e9f11");
    static object Resource(Guid id) => new { id, name=id==Room?"Аудитория Р-237":"Проектор",type=id==Room?"room":"equipment" };
    static Guid User(HttpContext c) => Guid.Parse(c.User.FindFirst("sub")!.Value);
    static bool Manages(HttpContext c,Guid resource) => c.User.FindAll("managed_resource").Any(x=>Guid.TryParse(x.Value,out var id)&&id==resource);
    static Guid Id(string value,string field) => Guid.TryParseExact(value,"D",out var id)?id:throw ApiError.Invalid(field);
    static DateTimeOffset Local(DateTimeOffset t) => t.ToOffset(TimeSpan.FromHours(5));
    static DateTimeOffset Time(string value,string field) =>
        Regex.IsMatch(value,@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2})$") &&
        DateTimeOffset.TryParse(value,CultureInfo.InvariantCulture,DateTimeStyles.None,out var t)? t.ToUniversalTime():throw ApiError.Invalid(field);

    static async Task<byte[]> Body(HttpContext c)
    {
        const int max=16384;
        if(c.Request.ContentLength>max) throw new ApiError(413,"payload_too_large","Тело превышает 16 КБ");
        var bytes=new byte[max+1];
        var length=await c.Request.Body.ReadAtLeastAsync(bytes,bytes.Length,false,c.RequestAborted);
        if(length>max) throw new ApiError(413,"payload_too_large","Тело превышает 16 КБ");
        return bytes[..length];
    }

    static (Guid resource,DateTimeOffset start,DateTimeOffset end) Parse(byte[] body)
    {
        using var json=JsonDocument.Parse(body);
        var root=json.RootElement;
        if(root.ValueKind!=JsonValueKind.Object) throw ApiError.Invalid("body","wrong_type");
        var seen=new HashSet<string>();
        foreach(var member in root.EnumerateObject())
        {
            if(member.Name is not ("resourceId" or "start" or "end")) throw ApiError.Invalid(member.Name,"unknown_field");
            if(!seen.Add(member.Name)) throw ApiError.Invalid(member.Name);
        }
        string Required(string key)
        {
            if(!root.TryGetProperty(key,out var v)) throw ApiError.Invalid(key,"required");
            return v.ValueKind==JsonValueKind.String?v.GetString()!:throw ApiError.Invalid(key,"wrong_type");
        }
        return (Id(Required("resourceId"),"resourceId"),Time(Required("start"),"start"),Time(Required("end"),"end"));
    }

    public static async Task<IResult> Create(HttpContext c,Database db)
    {
        var body=await Body(c);
        if(!string.Equals(c.Request.ContentType?.Split(';')[0].Trim(),"application/json",StringComparison.OrdinalIgnoreCase))
            throw new ApiError(415,"unsupported_media_type","Требуется application/json");
        var key=c.Request.Headers["Idempotency-Key"].ToString();
        if(key=="") throw new ApiError(400,"missing_idempotency_key","Требуется ключ повтора","Idempotency-Key");
        if(!Regex.IsMatch(key,@"\A[A-Za-z0-9_-]{8,64}\z")) throw ApiError.Invalid("Idempotency-Key");
        var owner=User(c);
        return await db.Run<IResult>(async s=>
        {
            await s.Execute("delete from creation_keys where owner_id=$1 and key=$2 and expires_at<=clock_timestamp()",owner,key);
            var existing=await s.Scalar("select booking_id from creation_keys where owner_id=$1 and key=$2",owner,key);
            if(existing is Guid id)
            {
                c.Items["job_id"] = id;
                var old=await s.GetAsync(id);
                try
                {
                    if(Parse(body)==(old.ResourceId,old.Start,old.End)) return Results.Ok(await View(s,old));
                }
                catch(Exception e) when(e is JsonException or ApiError) { }
                throw new ApiError(409,"idempotency_key_conflict","Ключ уже использован с другими параметрами","Idempotency-Key",new { bookingId=id });
            }
            var (resource,start,end)=Parse(body);
            if(resource!=Room && resource!=Equipment) throw new ApiError(404,"resource_not_found","Ресурс не найден","resourceId");
            var booking=Booking.Create(Guid.NewGuid(),owner,resource,start,end,s.UtcNow);
            if((await s.FindAsync(b=>b.UserId==owner && b.Status==BookingStatus.Requested)).Count>=5)
                throw new ApiError(429,"too_many_pending_requests","Ожидают проверки пять броней",null,new { limit=5 });
            c.Items["job_id"] = booking.Id;
            await s.AddWithRequestAsync(booking, Guid.Parse(c.TraceIdentifier));
            await s.Execute("insert into creation_keys(owner_id,key,booking_id) values ($1,$2,$3)",owner,key,booking.Id);
            return Results.Accepted("/api/bookings/"+booking.Id, await View(s,booking));
        });
    }

    static ApiError NoResource() => new(404,"resource_not_found","Ресурс не найден");
    static async Task<object> View(Session s,Booking b,bool managed=false)
    {
        var code=b.Status switch { BookingStatus.TimedOut=>"check_not_completed",BookingStatus.Expired=>"usage_not_marked",_=>b.RejectReasonCode };
        var data=new Dictionary<string,object?>
        {
            ["id"]=b.Id, ["resource"]=Resource(b.ResourceId),["status"]=b.Status.ToApiCode(),
            ["start"]=Local(b.Start),["end"]=Local(b.End),
            ["createdAt"]=Local((DateTime)(await s.Scalar("select created_at from bookings where id=$1",b.Id))!),
            ["updatedAt"]=Local((DateTime)(await s.Scalar("select updated_at from bookings where id=$1",b.Id))!)
        };
        if(managed) data["owner"]=new { name=b.UserId.ToString() };
        else
        {
            data["canCancel"]=b.Status==BookingStatus.Confirmed && s.UtcNow<b.Start;
            data["reason"]=code==null?null:new { code,message=code switch { "interval_taken"=>"Интервал занят","limit_exceeded"=>"Превышен лимит","usage_not_marked"=>"Использование не отмечено",_=>"Проверка не завершена" } };
        }
        return data;
    }

    public static Task<IResult> Get(HttpContext c,Database db,string bookingId) => db.Run<IResult>(async s=>
    {
        var b=await s.GetAsync(Id(bookingId,"bookingId"));
        if(b.UserId!=User(c)) throw ApiError.Missing();
        return Results.Ok(await View(s,b));
    });

    public static async Task<IResult> Change(HttpContext c,Database db,string bookingId,bool checkIn)
    {
        if((await Body(c)).Length!=0) throw ApiError.Invalid("body");
        return await db.Run<IResult>(async s=>
        {
            var b=await s.UpdateAsync(Id(bookingId,"bookingId"),b=>
            {
                if(checkIn ? !Manages(c,b.ResourceId) : b.UserId!=User(c)) throw ApiError.Missing();
                if(b.Status==(checkIn?BookingStatus.Used:BookingStatus.Cancelled)) return b;
                var now=s.UtcNow;
                if(b.Status==BookingStatus.Confirmed)
                {
                    if(!checkIn && now>=b.Start) throw new ApiError(409,"cancel_window_closed","Интервал уже начался",null,new { start=Local(b.Start) });
                    if(checkIn && now<b.Start) throw new ApiError(409,"check_in_too_early","Интервал ещё не начался",null,new { start=Local(b.Start) });
                    if(checkIn && now>=b.End) throw new ApiError(409,"check_in_window_closed","Интервал закончился",null,new { end=Local(b.End) });
                }
                if(checkIn) b.CheckIn(); else b.Cancel();
                return b;
            });
            return Results.Ok(await View(s,b,checkIn));
        });
    }

    static object Page<T>(HttpContext c,IReadOnlyList<T> rows,Func<T,Guid> id)
    {
        var q=c.Request.Query;
        var limit=20;
        if(q.ContainsKey("limit") && (!int.TryParse(q["limit"],out limit)||limit<1||limit>100)) throw ApiError.Invalid("limit","out_of_range");
        var offset=0;
        if(q.ContainsKey("cursor"))
        {
            var cursor=Id(q["cursor"].ToString(),"cursor");
            while(offset<rows.Count && id(rows[offset])!=cursor) offset++;
            if(offset==rows.Count) throw ApiError.Invalid("cursor");
            offset++;
        }
        var items=rows.Skip(offset).Take(limit).ToArray();
        return new { items,nextCursor=offset+items.Length<rows.Count?id(items[^1]).ToString():null };
    }
    // The creation cutoff is fixed by the first page. The position remains valid
    // when the last item is cancelled or expires before the next request.
    static async Task<IResult> BookingPage(HttpContext c,Session s,IEnumerable<Booking> rows,bool managed)
    {
        var q=c.Request.Query;
        var limit=20;
        if(q.ContainsKey("limit") && (!int.TryParse(q["limit"],out limit)||limit<1||limit>100))
            throw ApiError.Invalid("limit","out_of_range");
        var now=s.UtcNow;
        var cutoff=now.UtcTicks;
        (int group,long start,Guid id)? after=null;
        if(q.TryGetValue("cursor",out var cursor))
        {
            var parts=cursor.ToString().Split('.');
            if(parts.Length!=4 || !long.TryParse(parts[0],out cutoff) || cutoff<0 || cutoff>now.UtcTicks ||
                !int.TryParse(parts[1],out var group) || group is <0 or >1 ||
                !long.TryParse(parts[2],out var start) || !Guid.TryParseExact(parts[3],"N",out var id))
                throw ApiError.Invalid("cursor");
            after=(group,start,id);
        }
        (int group,long start,Guid id) Position(Booking b)
        {
            bool current=managed || (b.End>now && b.Status is BookingStatus.Requested or BookingStatus.Confirmed or BookingStatus.Used);
            return (current?0:1,current?b.Start.UtcTicks:-b.Start.UtcTicks,b.Id);
        }
        var items=new List<object>();
        string? last=null;
        foreach(var b in rows.OrderBy(Position))
        {
            var pos=Position(b);
            if(after.HasValue && pos.CompareTo(after.Value)<=0) continue;
            var created=(DateTime)(await s.Scalar("select created_at from bookings where id=$1",b.Id))!;
            if(created.Ticks>cutoff) continue;
            if(items.Count==limit) return Results.Ok(new { items,nextCursor=last });
            items.Add(await View(s,b,managed));
            last=$"{cutoff}.{pos.group}.{pos.start}.{pos.id:N}";
        }
        return Results.Ok(new { items,nextCursor=(string?)null });
    }
    public static Task<IResult> List(HttpContext c,Database db)=>db.Run(async s=>
        await BookingPage(c,s,await s.FindAsync(b=>b.UserId==User(c)),false));
    public static Task<IResult> Managed(HttpContext c,Database db,string resourceId)=>db.Run(async s=>
    {
        var id=Id(resourceId,"resourceId");
        if((id!=Room&&id!=Equipment)||!Manages(c,id)) throw NoResource();
        var q=c.Request.Query;
        var from=q.ContainsKey("from")?Time(q["from"].ToString(),"from"):s.UtcNow;
        var to=q.ContainsKey("to")?Time(q["to"].ToString(),"to"):from.AddDays(7);
        if(to<=from || to-from>TimeSpan.FromDays(31)) throw ApiError.Invalid("to","out_of_range");
        var rows=await s.FindAsync(b=>b.ResourceId==id && b.Status==BookingStatus.Confirmed && b.End>from && b.Start<to);
        return await BookingPage(c,s,rows.OrderBy(b=>b.Start).ThenBy(b=>b.Id),true);
    });
    public static Task<IResult> Search(HttpContext c,Database db)=>db.Run<IResult>(async s=>
    {
        var q=c.Request.Query;
        var type=q["type"].ToString();
        if(type=="") throw ApiError.Invalid("type","required");
        var id=type switch { "room"=>Room,"equipment"=>Equipment,_=>throw new ApiError(400,"unknown_resource_type","Неизвестный тип ресурса","type",new { allowed=new[]{"room","equipment"} }) };
        var start=Time(q["start"].ToString(),"start");
        var end=Time(q["end"].ToString(),"end");
        if(end<=start) throw new ApiError(400,"invalid_interval","Окончание должно быть позже начала","end");
        var busy=await new InMemoryBookingCheckReader(s).HasActiveOverlapAsync(id,start,end,c.RequestAborted);
        var items=busy?Array.Empty<object>():new[]{Resource(id)};
        return Results.Ok(Page(c,items,_=>id));
    });
}


