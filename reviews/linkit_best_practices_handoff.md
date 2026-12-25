# Handoff — LinKit Best Practices Review (Gemini)

**Ngày:** 2026-12-06  
**Nguồn review:** `reviews/linkit_best_practices_review.md`  
**Trạng thái workspace:** build xanh, test xanh; CommerceSample 22/22 với Docker (8 unit + 14 integration) và PostgreSQL provider tests pass. SQL Server/MySQL/Oracle và Redis Cluster 3-node thật chưa có môi trường; AOT publish bị chặn bởi thiếu C++ linker trên máy.

> [!IMPORTANT]
> **Current state — đọc mục này trước.** Các mục 8–21 là revision history theo từng vòng review, không phải trạng thái hiện tại.
>
> | Nhóm | Đang còn |
> |---|---|
> | Code/security | Raw repository: default `IRepository` now safe for guarded entities; custom `[DataRepository]` with extra query methods still uses raw (documented). Redis Cluster now per-node pool/local redirect; multi-key/prefix cluster semantics still limited. |
> | API/validation | `GetRepository(tenantId)` now throws instead of silently ignoring tenant; `[Idempotent]` deprecated; Saga deep clone is application contract. |
> | Verification gap | SQL Server/MySQL/Oracle; RabbitMQ lifecycle/confirm; AOT publish smoke; real Redis cluster harness; cross-assembly background-job test. |
>
> **Đã xanh:** build 0/0; Messaging 307 × 3 TFM; Json 72 × 3 TFM; Generator 14; CommerceSample 22/22 với Docker; PostgreSQL provider 3 test độc lập (Outbox, ComplexQuery, KeyTypes).

---

## 8. Đối chiếu source lần hai (phản hồi độc lập sau audit)

Phần này là kết quả đọc lại toàn bộ source của repository sau khi đã đối chiếu với các thay đổi trong handoff và chạy lại solution test. Mục đích là sửa các claim chưa chính xác trong review/handoff đầu, không lặp lại mọi nhận xét đã nêu ở mục 5.

### 8.1. Các fix đã được xác nhận từ source

| Mã | Kết luận đối chiếu |
|---|---|
| DIFF-C1 | Xác nhận fix hợp lệ. Endpoint sinh overload `Result<T>` typed và bóc payload cho OpenAPI. Cần publish AOT smoke với một ứng dụng dùng `JsonSerializerContext`; unit test generator compile chưa thay thế được test native publish. |
| DIFF-C2 | Xác nhận fix hợp lệ. Admission breaker được gọi một lần trước retry, generation được truyền trong toàn bộ operation. Cancellation có nhánh `CancelProbe`. |
| DIFF-C3 | Xác nhận fix SQL/handoff ở mức source; MySQL purge, SQL Server DLQ và Oracle parameter order đã thay đổi đúng. Vẫn chưa có bằng chứng provider integration trên SQL thật. |
| DIFF-C4 | Xác nhận fix hợp lệ trong options setup và producer. Đây là security/configuration fix quan trọng. |
| DIFF-C6 | Xác nhận fix race sort. Cache dùng `long LastAccessTicks` và Volatile; eviction snapshot ticks trước khi sort. |
| Tenancy | Xác nhận phần clear ambient và validate tenant header đã được thực thi. Phần tenant qua Outbox có thể nằm trong scope batch; scope tenant thực tế phụ thuộc interceptor và message processing. |
| Hybrid cache | Xác nhận bỏ kiểm tra L2 ở fast path và re-check một lần trong flight. Prefix invalidation đã di chuyển Redis SCAN/DEL ra sau các gate. |
| DataGenerator | Xác nhận soft-delete `_pagedItemsSql`, so sánh tenant/soft bằng `OrdinalIgnoreCase`, `SetTenant` theo property, và escape dấu `"` đã được sửa. |

### 8.2. Các claim trong Gemini cần điều chỉnh

1. **Claim `{Entity}Repository/IRepository<T,TId>` luôn không enforce tenant/concurrency cần chấm dứt.**

   [Repository.cs](../LinKit/LinKit.Data/Repository.cs) trong source hiện tại đã:
   - bắt buộc tenant cho write tenant entity;
   - kiểm tra entity không thuộc tenant khác;
   - thêm tenant và soft-delete predicate vào key/delete/update;
   - dùng optimistic version trong update/delete.

   Vì vậy đây không phải chứng minh rằng toàn bộ implementation `IRepository<T,TId>` đều bị cross-tenant. Tuy nhiên, Gemini vẫn đúng ở phần rủi ro còn lại: overload migration `GetRepository<T,TId>(tenantId)` chỉ resolve một repository có scope DI hiện tại; nó không truyền `tenantId` vào session/repository. Raw SQL hoặc custom partial có thể bypass typed repository. Mức độ ưu tiên nên là **P1 security**, không phải nhận định blanket.

2. **Migration fix đã giải quyết Oracle crash, nhưng chưa giải quyết toàn bộ tenant API.**

   [MigrationContext.cs](../LinKit/LinKit.Data/Migrations/MigrationContext.cs) truyền `LinKitDataOptions.CommandConfigurator` vào `GetMigrationRepository`, nên đây là fix hợp lệ cho bind/Oracle.

   [MigrationContext.cs](../LinKit/LinKit.Data/Migrations/MigrationContext.cs) vẫn để:
   ```csharp
   public IRepository<TEntity, TId> GetRepository<TEntity, TId>(string? tenantId)
       => Services.GetRequiredService<IRepository<TEntity, TId>>();
   ```
   nên tham số `tenantId` hoàn toàn không tác động.

   Hai API này nên tách rõ contract:
   - `GetRepository` dành DI repository, không phải migration seed.
   - `GetMigrationRepository` mới được dùng cho migration và tenant explicit.

   Hoặc refactor `GetRepository` để tạo session/mapping bound tenant; không được để overload trông giống isolation nhưng không có enforcement.

3. **Redis Cluster phải giữ nguyên mức blocker.**

   Source tại [Resp2RedisClient.cs](../LinKit/LinKit.Caching/Resp2RedisClient.cs) vẫn chứa một `_pool`, `_redirect`/`_askPending` toàn cục. Handoff không làm giảm rủi ro này; [Mục 5.1](#5-việc-còn-lại--ưu-tiên-và-hướng-xử-lý) vẫn là blocker.

4. **Outbox scope đã sửa lifecycle nhưng vẫn chưa đạt scope theo tenant/message.**

   `CreateAsyncScope` đúng với `IAsyncDisposable`, nhưng một scope vẫn bao trùm cả batch. Nếu producer/store hoặc tenant interceptor resolve tenant-scoped services dựa trên ambient tenant khác cho từng message, scope cần được xác lập tại từng message. Kết luận hiện tại không nên tuyên bố vấn đề đã sạch hoàn toàn.

### 8.3. Lỗ hổng/handoff claim đã được xác nhận trong source lần hai

| Vấn đề | Mức độ | Trạng thái |
|---|---|---|
| Redis cluster dùng chung pool và redirect state | P0 | Chưa sửa, confirm bằng source |
| RabbitMQ DLX/target unroutable requeue | P1 | Đã thêm backoff cho Retry và DeadLetter, nhưng `BasicNack(requeue: true)` + `mandatory: true`, confirm và channel lifecycle vẫn chưa được test bằng broker thật. |
| RabbitMQ dispose/channel lock race | P1 | Có nguy cơ thực sự; callback không được join trước `channel.Dispose()`, dù `Received` và ACK/failure có đồng bộ bằng `SemaphoreSlim`. |
| RabbitMQ `WaitForConfirms` chạy đồng bộ trong callback/channel lock | P1 | Xác nhận. Sử dụng API sync của RabbitMQ.Client trên luồng consumer. |
| `[Idempotent]` không được generator/messaging runtime đọc | P1 | Xác nhận bằng source. Attribute hiện không cung cấp bảo vệ duplicate. |
| `AddBackgroundJobs()` chỉ đăng ký keyed mediator, không bảo đảm CQRS handler/behavior | P1 | Xác nhận. Nếu app chỉ gọi extension này, handler DI có thể thiếu. |
| gRPC mediator tạo toàn bộ client trong constructor | P1/P2 | Xác nhận. `GrpcClientMediator` eager tạo client cho toàn bộ endpoint. Có thể đẩy lỗi channel/activator/credentials sang mediator construction. |
| CQRS generator lưu symbol/location trong incremental model | P1/P2 | Xác nhận. `CqrsServicesComparer` vẫn so sánh `ISymbol` và `Location`; phần này phụ thuộc compilation churn trong IDE. |
| Data generator lưu `Location` trong model | P1/P2 | Xác nhận; so source span/file path. Nó đã có structural comparer, nhưng vẫn giữ Roslyn location. |
| Json `TryConvert<T>` dùng boxing trung gian `object?` | P2 | Xác nhận. Đây là allocation hot-path, nhưng chưa phát hiện sai kết quả vượt ngoài test. |
| Saga in-memory live-state | P1 | Đã sửa phần top-level leak: `SaveAsync` lưu clone; `FindByCorrelationIdAsync` và `GetStuckAsync` trả detached clone. Còn cần deep-clone contract cho custom mutable reference fields. |

### 8.4. Các claim review không còn đúng hoặc cần hạ mức

- **Saga compensation:** không còn tình trạng hạ compensatable state hoàn toàn bỏ qua compensation ledger. Source hiện đã skip step đã compensate và không đánh dấu nếu compensation ném lỗi. Nhưng compensation của `ExecuteStepAsync` và `ExecuteStepsAsync` không cùng mức xử lý khi Saga save compensation lỗi. `_failed step` và `executedSteps` vẫn cần test race/concurrency; hạ mức còn lại là P1/P2, không phải thiếu toàn bộ compensation.
- **DataSession `SharedUnitOfWork`:** source đã gọi `shared.EnsureConnectionAsync(ct)` trong `OpenAsync`, nên review claim nhánh reconnect bị bỏ qua không còn đúng. Vẫn cần test đóng/mất connection của unit of work, nhưng không coi là bug đã xác nhận.
- **DST Scheduler:** source đã có bước xử lý invalid time bằng 15 phút và ambiguous time chọn offset lớn hơn. Có thể vẫn có edge case quanh monthly/DST hoặc timezone provider không xác định, nhưng không còn bằng chứng “clamp 100ms”; nên hạ từ Critical/P1 sang P2 chờ regression test.
- **TableModel lazy key/tenant/version:** source cache `Key`, `SoftDeleteColumn`, `VersionColumn`, `TenantColumnCount`. Đây là optimization, không phải bug mất an toàn mặc định. Hạ từ P1 xuống P2/P3.
- **JsonPath cache:** source dùng `ConcurrentDictionary` có clear có giới hạn 1024 và bỏ qua long path >128. Không thấy global lock. Đánh giá P2 về allocation/cache growth vẫn hợp lý, nhưng cần loại mô tả “global lock”.
- **Generator model:** Gemini đúng về rủi ro cache; source chứa `ISymbol`, `ITypeSymbol`, `Location`. Tuy nhiên đây là rủi ro incremental build trong IDE, không đủ bằng chứng là mất source ở compilation thường. Hạ P2 trừ khi benchmark/IDE test chứng minh regenerate sai.
- **Build hygiene:** chưa chứng minh `.tmp-agent`/`rd.xml` ảnh hưởng build/package; list này nên giữ là maintenance P2/P3, không release blocker.

### 8.5. Vấn đề mới nên thêm sau audit

1. **Outbox lease và processed lease SQL cần test provider thật.**
   Các thay đổi lease fencing và SQL parameter đang logic hợp lý, nhưng chưa có integration test PostgreSQL/SQL Server/MySQL/Oracle. Handoff không nên nói “fixed Oracle” dưới nghĩa đã verified.

2. **Outbox batch scope phải có test tenant-isolated.**
   Test tenancy hiện kiểm tra interceptor và ClearScope, nhưng chưa chứng minh nhiều tenant trong một batch dùng đúng DI tenant-scoped services.

3. **RabbitMQ channel operations cần có test kết thúc callback.**
   Cần test channel shutdown trong lúc handler đang chạy, basic.return, reconnect và confirm timeout. Unit test hiện chưa thấy cơ chế chờ callback.

4. **Saga live-state leak đã có regression test.**
   Test `SavedCallerMutationDoesNotLeakIntoStoredState` xác nhận mutation `CurrentState` sau `SaveAsync` không lọt vào store. Cần bổ sung test cho mutable nested fields theo clone contract của custom state.

5. **Redis cluster chưa có test.**
   Không coi Redis cluster test bằng một Redis seed là đủ. Cần tối thiểu MOVED thật, ASK thật, 3 node, TLS, database 0, multi-thread và multi-key.

### 8.6. Xếp hạng release sau audit lần hai

**Release blockers được xác nhận:**
1. Redis Cluster per-endpoint routing/pooling.
2. Tenant/migration API bypass hoặc tenant identity không có enforcement rõ.
3. `[Idempotent]` claim API không hoạt động như docs.
4. RabbitMQ unroutable/DLX busy-loop và channel lifecycle.
5. AddBackgroundJobs-only DI regression.
6. Saga live-state mutation và một số compensation/concurrency edge.

**Không nên giữ mức blocker:**
- DataSession SharedUnitOfWork (sửa source đã call EnsureConnectionAsync).
- TableModel lazy cache (optimization/caching issue).
- Json global cache lock (không có lock, chỉ cache clearing).
- Generator ISymbol (rủi ro incremental/P2, chưa phải source loss).

## 10. Đánh giá DeepSeek sau khi đã tối ưu

### 10.1. Những fix đã đạt yêu cầu

1. **Saga live-state isolation:** fix đúng root cause. `SaveAsync` lưu clone thay vì caller instance, test mutation caller sau save không làm thay đổi state. `TimeProvider` cho stuck-saga cũng là thay đổi testability hợp lý.
2. **RabbitMQ DLX backoff:** fix đúng phần hot-loop nếu target DLX không có queue. Backoff trước dead-letter publish, không chỉ trước retry, là cải tiến trực tiếp.
3. **`[Idempotent]`:** không implement attribute, nhưng đổi thành `[Obsolete]` và nêu rõ dùng `IInboxStore.TryMarkProcessedAsync` là phản hồi đúng cách. Đây không tạo security claim sai trong API; consumer được yêu cầu chủ động implement transactionality.
4. **Background job DI:** guard trong generated `AddBackgroundJobs()` có thể xử lý job-only app. Hướng làm tránh bỏ CQRS handler nếu app quên gọi composition extension.

### 10.2. Những fix vẫn chưa đủ

1. **Saga:** clone chưa giải được compensation/concurrency edge hoàn chỉnh. Cần test hai worker, compensation thất bại, save compensation race và saga state sau retry.
2. **RabbitMQ:** busy-loop đã giảm độ bộc lộ, nhưng `WaitForConfirms` sync, channel lock lifecycle và callback shutdown vẫn có thể race. Vẫn chưa có test broker/real channel.
3. **Background jobs:** chưa chứng minh runtime guard hoạt động trên job-only app, cross-assembly CQRS hoặc app đã thêm keyed/unkeyed mediator khác. Test hiện tại chủ yếu kiểm tra source generation.
4. **PostgreSQL:** đã pass test trên database sạch; không chứng minh SQL Server/MySQL/Oracle.
5. **Redis:** không có thay đổi trong source, cluster routing/pooling vẫn chưa production-ready.
6. **Repository tenant:** không có thay đổi DI mặc định. Handoff nên dùng bằng chứng raw SQL cụ thể thay vì xếp tất cả repository là cross-tenant.

### 10.3. Nhận định quality của đợt DeepSeek

- Không che giấu risk hay tuyên bố “fixed” cho DIFF-C5.
- Các regression test được thêm trực tiếp vào branch/suite liên quan.
- Các claim về PostgreSQL hiện đã được sửa thành database-specific; không còn đánh đồng clean database với dirty Commerce database.
- Phần [Idempotent] được xử lý đúng như API deprecation, không giả vờ implement ngay.
- Mức độ hoàn thiện: **P0/P1 core đã giảm đáng kể, nhưng chưa đủ release** khi Redis Cluster và raw repository tenant vẫn là blockers.

**Điểm release cập nhật:**
- Unit/build: xanh.
- Commerce Docker end-to-end: xanh 19/19.
- PostgreSQL integration: xanh 3/3 trên database sạch net10.
- SQL Server/MySQL/Oracle: chưa xác minh.
- Redis Cluster: chưa xác minh.
- RabbitMQ lifecycle/DLX: chưa có broker test đầy đủ.
- AOT publish: chưa xác minh.

## 11. Phản hồi của DeepSeek cho review lần ba

### 11.1. Đánh giá tổng thể

Review lần ba của Copilot **bám sát source và đáng tin hơn bản Gemini ban đầu**. Các kết luận chính đều đúng:

- Các fix DIFF-C1/C2/C3/C4/C6, Tenancy, Hybrid cache và DataGenerator đã được xác nhận đúng hướng.
- Saga `SaveAsync` clone, RabbitMQ DLX backoff, `[Idempotent]` obsolete và background-job DI guard là các cải thiện thực chất, không phải chỉnh sửa hình thức.
- Kết luận “chưa đủ release” là chính xác: Redis Cluster và raw `{Entity}Repository` vẫn là blocker.

### 11.2. Điểm đồng ý

1. **Saga:** clone đúng root cause top-level leak và test hiện tại xác nhận caller mutation không còn ảnh hưởng state đã lưu. Phần compensation/concurrency vẫn cần test riêng; không nên tuyên bố đã sửa toàn bộ state machine.
2. **RabbitMQ:** DLX backoff làm giảm busy-loop thật, nhưng chưa chứng minh channel lifecycle/confirm. Đồng ý giữ P1.
3. **PostgreSQL:** chỉ có bằng chứng PostgreSQL; SQL Server/MySQL/Oracle vẫn chưa verify. Đồng ý.
4. **Redis Cluster:** không thay đổi source; vẫn P0.
5. **Background jobs:** guard generator đúng hướng nhưng chưa có runtime test cho job-only app; đồng ý.

### 11.3. Điểm cần đính chính / nhấn mạnh

1. **Raw `{Entity}Repository` không chỉ là “thiếu bằng chứng tài liệu”.**
   Đây là lỗ hổng thực tế: DI mặc định trỏ `IRepository<TEntity,TId>` vào raw generated repository không có tenant/version predicate. Vì vậy mục 10.2.6 phải giữ mức **P0/P1 security code change**, không chỉ là việc bổ sung bằng chứng. Cần sửa registration/implementation trước release; test cross-tenant chỉ để chứng minh sau khi sửa.

2. **Saga clone hiện chỉ detached top-level object.**
   `SagaData.Clone` dùng `MemberwiseClone`, nên các collection/dictionary trong state con vẫn có thể chia sẻ giữa caller và store. Test hiện tại chỉ đổi `CurrentState` (string). Cần ghi rõ contract: state có mutable reference fields phải override `Clone` hoặc dùng immutable records; nếu không, thêm test với `List/Dictionary` sẽ phát hiện leak. Đây là giới hạn cần nêu trong docs, không phải “đã sạch hoàn toàn”.

3. **Background job guard có edge keyed mediator.**
   Guard chỉ kiểm tra `IMediator` unkeyed. Nếu app đăng ký mediator keyed hoặc một mediator khác, guard có thể thêm unkeyed CQRS registration; cần runtime test cho:
   - app chỉ gọi `AddBackgroundJobs`,
   - app gọi cả `AddLinKitCqrs` + `AddBackgroundJobs`,
   - app có mediator keyed.

4. **“PostgreSQL 3/3” là ba test độc lập, không phải một suite đầy đủ.**
   Đã pass Outbox/Inbox, ComplexQuery, DataKeyTypes trên `linkit_test`; chưa chạy toàn bộ provider suite và chưa chạy SQL Server/MySQL/Oracle. Cần giữ wording database-specific.

5. **Saga compensation/concurrency:** chưa có bằng chứng mới; giữ P1 test gap. Không nên hạ xuống P2 chỉ vì clone đã sửa.

### 11.4. Kết luận release

Đồng ý với review lần ba: **chưa release**.

- Build/test hiện tại: xanh (303 × 3 Messaging, 72 × 3 Json, 14 Generator, 19/19 Commerce integration).
- Có thể merge các fix C1–C6 và high-value hiện tại nếu tách PR.
- Không release khi còn:
  1. Redis Cluster per-endpoint.
  2. Raw `{Entity}Repository` là default `IRepository`.
  3. RabbitMQ channel lifecycle/confirm chưa test.
  4. Chưa có AOT publish smoke.
  5. Chưa verify SQL Server/MySQL/Oracle.

### 11.5. Thứ tự đề xuất

1. Viết failing regression test cho raw `IRepository` cross-tenant + version, rồi sửa DI sang typed repository/adapter.
2. Implement Redis Cluster per-endpoint pool + 3-node integration test.
3. Thêm runtime test job-only app/background jobs.
4. Thêm RabbitMQ broker test cho DLX/enroute-return/channel shutdown.
5. Thêm AOT publish smoke cho endpoint `Result<T>`.
6. Chỉ sau đó mới đánh giá release.

---

## 9. Cập nhật sau audit lần hai (2026-12-06)

### 9.1. Đánh giá phần audit độc lập

Audit lần hai đúng ở các điểm sau:

- `DataSession.OpenAsync` đã gọi `SharedUnitOfWork.EnsureConnectionAsync`; claim “nhánh reconnect bị bỏ qua” trong review đầu không còn đúng. Hạ xuống P2 và cần regression test khi UnitOfWork mất connection.
- `TableModel` lazy key/tenant/version chỉ là tối ưu; không phải lỗi an toàn đã xác nhận. Giữ P2/P3 và cần benchmark trước khi đổi.
- `JsonPath` dùng `ConcurrentDictionary` có giới hạn/clear, không có global lock như mô tả ban đầu. Chỉ còn P2 về allocation/cache growth.
- `Scheduler` đã có xử lý invalid time và ambiguous offset; claim “clamp 100ms” cần hạ xuống P2 và phải có regression DST cụ thể trước khi sửa.
- Saga compensation không còn thiếu toàn bộ ledger; chỉ còn edge concurrency/state machine. `InMemorySagaRepository.SaveAsync` là lỗi thật và đã sửa trong đợt này.

Audit lần hai **đúng một phần** ở claim `IRepository`:

- `Repository<TEntity, TKey>` và `{Entity}TypedRepository` thực sự enforce tenant/soft-delete/version.
- Nhưng `IRepository<TEntity, TId>` mặc định vẫn được DI trỏ tới **raw generated `{Entity}Repository`** (`DataGenerator` phát SQL `_selectByIdSql`/`_updateSql` không có tenant/version). Vì vậy **không được hạ toàn bộ finding xuống “chỉ migration overload”**: đây vẫn là blocker bảo mật P0/P1 cho consumer dùng `IRepository` trên entity multi-tenant.
- `IMigrationContext.GetRepository(tenantId)` vẫn bỏ qua `tenantId`; đây là lỗi API riêng, không thay thế finding raw repository.

Kết luận: giữ **Redis Cluster** và **`{Entity}Repository`/`IRepository` raw** là release blocker; không đánh dấu là “đã sửa”.

### 9.2. Các fix bổ sung trong đợt này

- **Saga in-memory live-state leak:** `InMemorySagaRepository.SaveAsync` lưu `Clone(data)` thay vì tham chiếu caller. Đã thêm `TimeProvider` tùy chọn cho stuck monitor và test `SavedCallerMutationDoesNotLeakIntoStoredState`. Fix được xác nhận bởi test suite.
- **Background job-only DI:** generated `AddBackgroundJobs()` giờ kiểm tra `IMediator` descriptor và gọi `AddLinKitCqrs()` nếu app chưa gọi. Generator test xác nhận source có thể build; chưa có test runtime service descriptor cho job-only app.
- **`[Idempotent]`:** đánh dấu `[Obsolete]` kèm hướng dẫn dùng `IInboxStore.TryMarkProcessedAsync`. Đây là đính chính API an toàn, không phải implementation idempotency. Consumer vẫn phải tự thực hiện inbox.
- **RabbitMQ DLX:** backoff cũng áp dụng cho `DeadLetter`, không chỉ `Retry`. Đây là partial fix cho busy-loop unroutable DLX, chưa xử lý lifecycle/confirm/channel race.
- **Tenancy:** `ClearScope` + validate charset (đã có trong mục 2.6).

### 9.3. Kiểm thử hiện tại

```text
dotnet build LinKit.sln -c Release
→ 0 warning / 0 error

dotnet test LinKit.sln -c Release --no-build
→ Messaging.Tests: 303 × 3 TFM pass, 11 skipped
→ Json.Tests:      72 × 3 TFM pass
→ Generator.Tests: 14 pass
→ CommerceSample:  5 unit pass; 14 integration skipped
```

Sau khi bật Docker Desktop và dùng database sạch:

```text
CommerceSample.Tests (LINKIT_COMMERCE_INTEGRATION=1): 19/19 pass
PostgreSQL Outbox/Inbox provider test:               1/1 pass trên linkit_test
ComplexQueryPostgreSqlTests:                         1/1 pass trên linkit_test
DataKeyTypeIntegrationTests.PostgreSqlKeyTypes:      1/1 pass trên linkit_test
```

Một lần chạy trước đó dùng database `commerce` đang có dữ liệu Commerce: PostgreSQL provider test thất bại vì tồn tại outbox hiện có làm `Assert.Single()` thất bại. Đây là lỗi test isolation, không phải lỗi provider. Các test trên database sạch `linkit_test` đã pass.

Chưa chạy do thiếu môi trường hoặc chưa có harness:

- SQL Server/MySQL/Oracle outbox provider integration.
- Redis Cluster test.
- RabbitMQ DLX/channel lifecycle test bằng broker thật.
- AOT publish smoke cho `Result<T>` generated endpoint.
- Giao diện/contract test cho raw `{Entity}Repository` multi-tenant.

Các test cần bổ sung trước khi release:

1. **AOT publish smoke** cho endpoint trả `Result<T>` có `JsonSerializerContext`.
2. **Provider SQL** cho MySQL purge, SQL Server DLQ, Oracle update và migration `configureCommand`.
3. **Tenant isolation của raw `{Entity}Repository`** (hiện sẽ fail/chứng minh lỗ hổng) sau khi chọn hướng sửa.
4. **Outbox batch nhiều tenant** để xác nhận scope DI/tenant cho từng message.
5. **Saga live-state** (đã thêm), thêm race compensation/`SagaConcurrencyException`.
6. **RabbitMQ** channel shutdown khi handler đang chạy, basic.return không route, reconnect, confirm timeout.

### 9.4. Danh mục blocker còn lại (sau khi cập nhật)

| Blocker | Trạng thái |
|---|---|
| Redis Cluster per-endpoint pool/redirect | Chưa sửa, cần cluster thật |
| `{Entity}Repository` raw là default `IRepository`, thiếu tenant/version | Chưa sửa — ưu tiên security |
| `GetRepository(tenantId)` bỏ qua tenant | Chưa sửa API |
| RabbitMQ DLX/channel lifecycle/confirm blocking | Mới giảm busy-loop, chưa xử lý lifecycle |
| `[Idempotent]` | Đã `[Obsolete]`, không implement và không thực thi inbox |
| AddBackgroundJobs DI | Đã thêm guard và generator test, cần test runtime job-only app |
| gRPC eager clients | Chưa sửa |
| Generator `ISymbol`/`Location` incremental | Chưa sửa, P2 |
| Saga compensation/concurrency edge | Một phần (clone), cần test race |
| DataSession SharedUnitOfWork reconnect | Audit hạ mức; cần regression test |
| Scheduler DST/monthly | P2, cần regression |
| Json conversion boxing/JsonPath growth | P2 |

---

## 1. Tóm tắt điều hành

Review của Gemini chỉ ra **10 lỗi Critical/High phát sinh trong git diff** và **9 nhóm vấn đề kiến trúc/bảo mật có sẵn**. Đợt này đã xử lý các lỗi P0 có thể sửa an toàn trong phạm vi hiện tại, bổ sung regression test, và ghi lại phần còn lại để không che giấu rủi ro.

**Đã sửa trong đợt này**

| Mã | Nội dung | Trạng thái |
|---|---|---|
| DIFF-C1 | `Result<T>` boxing/`TypedResults.Ok<object>` + `.Produces<Result<T>>` | ✅ Fixed + test |
| DIFF-C2 | Half-Open probe tự khóa ở retry attempt 1 + cancellation | ✅ Fixed + test |
| DIFF-C3 | MySQL purge, SQL Server DLQ `TOP`, Oracle param order, migration `configureCommand` | ✅ Source fixed / provider integration chưa verify |
| DIFF-C4 | `UseTls`, `DispatchConcurrency`, `RequestedHeartbeat`, `PublisherConfirmTimeout`, Kafka poll/session/retry | ✅ Fixed + test |
| DIFF-C6 | `EvictToMakeRoom` sort trên `LastAccessedUtc` đang bị sửa | ✅ Fixed (`LastAccessTicks` snapshot) |
| High (partial) | Outbox `CreateAsyncScope`; Tenancy `ClearScope` + validate header chars; Hybrid double L2 GET + prefix gate scope; DataGenerator soft-delete paged SQL, `SetTenant` property, case-insensitive flags, SQL escape | ✅ Fixed một phần |

**Chưa sửa (có chủ đích, xem mục 5)**

- DIFF-C5: Redis `ClusterMode` per-endpoint pool/global redirect — thay đổi lớn, cần test cluster thật.
- P1: `{Entity}Repository` (`IRepository<T,TId>`) vẫn không enforce tenant/concurrency — đây là **lỗ hổng bảo mật quan trọng nhất còn lại**.
- Các high/P1/P2 khác: RabbitMQ DLX busy-loop, SingleFlight CTS dispose/gap, Saga clone/compensation, Scheduler DST, `[Idempotent]`, gRPC eager clients, generator `ISymbol`/`Location`, Json cache/boxing, build hygiene.

---

## 2. Chi tiết các thay đổi đã thực hiện

### 2.1. DIFF-C1 — kiểu tĩnh cho `Result<T>` và OpenAPI

**Vấn đề:** `ToResult<T>(T result)` nhận `Result<T>` dưới dạng `T`, nên `GetRawValue()` trả `object?`; `TypedResults.Ok(object)` làm mất kiểu tĩnh, NativeAOT có thể không tìm thấy `JsonTypeInfo<object>`. `.Produces<Result<T>>` cũng mô tả sai body.

**Đã sửa** trong `LinKit/Generator/Generators/EndpointsGeneratorPart.cs`:

- Sinh thêm overload:
  ```csharp
  private static IResult ToResult<T>(LinKit.Core.Results.Result<T> result, int statusCode = 200)
  ```
  Dùng `result.Value` và `TypedResults.Ok<T>/Created<T>/Accepted<T>` — không boxing.
- Failure vẫn đi qua overload `Result` hiện có (Problem/ValidationProblem).
- `OpenApiPayloadType(...)` bóc `global::LinKit.Core.Results.Result<TPayload>` thành `TPayload` trước khi sinh `.Produces<...>()`.

**Test:** `EndpointsGeneratorTests.ResultEndpointsKeepThePayloadTypeForAotAndOpenApi` kiểm tra:
- có overload `Result<T>`,
- `.Produces<int>(200)`,
- không còn `.Produces<...Result<int>>`,
- generated source compile.

### 2.2. DIFF-C2 — Half-Open probe và cancellation

**Vấn đề:** `breaker.CanExecute` nằm trong vòng retry. Khi HalfOpen probe lỗi tạm thời và retry, lần retry bị coi là probe thứ hai → `CircuitBreakerOpenException`, probe flag kẹt 30s.

**Đã sửa**:

- `ResiliencePipeline.ExecuteAsync<T>` gọi `CanExecute` **một lần trước vòng lặp**, giữ `generation` cho cả operation.
- Thêm `CircuitBreakerState.CancelProbe(long generation)` để nhả probe khi caller cancel (kể cả cancel trong `Task.Delay` retry) mà không mở mạch sai.
- Timer callback trong `RunWithTimeoutAsync` bắt `ObjectDisposedException`.

**Test:** `HalfOpenProbeCanRetryWithoutRejectingItsOwnRetry` (fail lần đầu, advance 11s, retry lần 2 thành công, breaker Closed).

### 2.3. DIFF-C3 — SQL đa provider

Đã sửa trong `LinKit.Outbox.Data/AdoNetOutboxStore.cs`:

- **MySQL purge:** dùng `DELETE ... WHERE ... LIMIT n` thay vì `IN (SELECT ... LIMIT n)` (tránh MySQL 1235 + 1093).
- **SQL Server dead letter:** `GetDeadLetteredAsync` dùng `SELECT TOP (n)`; trước đó `LimitClause` trả rỗng và kéo cả bảng.
- **Oracle `UpdateStatusAsync`:** thêm parameter theo đúng thứ tự xuất hiện trong SQL (`processedAtUtc`/`lastError` → `nextAttemptAtUtc` → `maxRetries` → `id` → `lockOwner`) để ODP.NET bind theo vị trí không gán UUID vào `TIMESTAMP`.

Đã sửa trong `LinKit.Data`:

- `MigrationContext.GetMigrationRepository` lấy `LinKitDataOptions.CommandConfigurator` từ DI và truyền vào `DataSession` nội bộ, nên Oracle migration có `BindByName` thay vì crash vì `configureCommand == null`.
- `DataSession` internal constructor nhận `configureCommand` tùy chọn.

**Chưa sửa:** `IMigrationContext.GetRepository(tenantId)` vẫn bỏ qua `tenantId`; tài liệu đã ghi rõ dùng `GetMigrationRepository(tenantId)` cho code-first. Cần quyết định API (xem mục 5).

### 2.4. DIFF-C4 — AOT options binder

Đã sửa:

- `RabbitMqOptionsSetup`: bind `DispatchConcurrency`, `RequestedHeartbeat`, `UseTls`, `PublisherConfirmTimeout` (TimeSpan invariant).
- `KafkaOptionsSetup`: bind `MaxPollIntervalMs`, `SessionTimeoutMs`, `ProcessingRetryDelay`.
- `RabbitMqProducer`: dùng `_confirmTimeout` từ options (`PublisherConfirmTimeout`), không hardcode 5s.

**Test:** `MessagingHardeningTests.RabbitMqOptionsSetupBindsTls...` và `KafkaOptionsSetupBindsPoll...`.

### 2.5. DIFF-C6 — cache eviction sort race

Đã sửa `InMemoryCacheProvider`:

- `CacheEntry.LastAccessedUtc` → `long LastAccessTicks`; đọc/ghi bằng `Volatile`.
- `IsExpired` dùng ticks.
- `EvictToMakeRoom` chụp snapshot `(Ticks, KeyValuePair)` trước khi `Sort`, nên không còn `IComparer.Compare() ... inconsistent results`.
- Expired scan/sample vẫn bounded (O(sample)), capacity check/insert dưới write gate.

### 2.6. Các sửa high-value khác

- **Outbox:** `OutboxPublisherService` chuyển `using var scope = CreateScope()` → `await using var scope = CreateAsyncScope()`.
- **Tenancy:** `ITenantAccessor.ClearScope()` + `TenantAccessor.ClearScope()`; `TenantConsumeInterceptor.Enter` khi message không có tenant **clear ambient** (không kế thừa tenant cũ); `BeginScope(string)` validate bằng `TenantPropagation.IsValidTenantId` để khớp với header injector.
- **Hybrid cache:** `GetOrCreateCoreAsync` chỉ check L1 ngoài flight, L2 check đúng một lần trong flight; prefix invalidation nhả gate trước khi chạy Redis SCAN/DEL (giảm freeze).
- **DataGenerator:**
  - `_pagedItemsSql` ANSI có `WHERE softCol IS NULL` (trước đó bỏ sót).
  - `SetTenant` map đúng property khi `[Column("...")]` khác tên property.
  - `isTenant`/`isSoft` so sánh `OrdinalIgnoreCase`.
  - escape `"` trong embedded SQL `@"..."`.

---

## 3. Kiểm chứng

```text
dotnet build LinKit.sln -c Release
→ Build succeeded. 0 Warning(s), 0 Error(s)

dotnet test LinKit/LinKit.sln -c Release --no-restore
→ Json.Tests       72 × 3 TFM
→ Messaging.Tests  303 × 3 TFM, 11 provider tests skipped
→ Generator.Tests  14
→ CommerceSample    5 unit (14 integration bị skip vì thiếu LINKIT_COMMERCE_INTEGRATION)
```

Kết quả audit lần hai đã chạy lại toàn bộ solution test bằng `dotnet test LinKit/LinKit.sln -c Release --no-restore`:
- Không có test fail.
- 303 test pass trên mỗi TFM của `LinKit.Messaging.Tests` (909 pass/lượt chạy).
- 72 test pass trên mỗi TFM của `LinKit.Json.Tests` (216 pass/lượt chạy).
- 14 test pass cho `LinKit.Generator.Tests`.
- Commerce: 5 pass; 14 integration test bị skip.
- Các provider integration test SQL và Redis cluster vẫn không chạy.

**Lưu ý:** CommerceSample integration đã chạy lại **19/19 pass** sau khi bật Docker Desktop. PostgreSQL provider tests (`DatabaseProviderIntegrationTests.PostgreSql...`, `ComplexQueryPostgreSqlTests`, `DataKeyTypeIntegrationTests.PostgreSql...`) cũng pass trên database sạch `linkit_test`. SQL Server/MySQL/Oracle và Redis Cluster vẫn chưa có môi trường để chạy.

---

## 4. Những điểm review cần lưu ý / đính chính

- Review đúng ở các P0 đã sửa. Một số mô tả cần cập nhật sau đợt này:
  - `CacheProvider.EvictToMakeRoom` không còn sort live `LastAccessedUtc`; dùng tick snapshot.
  - `OutboxPublisherService` đã dùng `CreateAsyncScope`, nhưng **vẫn dùng một scope cho cả batch**. Tenant được xử lý bằng `MessageConsumeInterceptors.Enter` cho từng message; nếu cần scope DI riêng theo tenant/message thì phải mở scope trong vòng lặp (tốn allocation hơn).
  - `TenantConsumeInterceptor` giờ trả về scope clear thay vì `null`; test cũ đã cập nhật.
- Review đề xuất `GetMigrationRepository`/`GetRepository`; hiện `GetMigrationRepository` dùng được, còn overload `GetRepository(tenantId)` vẫn chỉ là DI adapter, không enforce tenant (xem mục 5).
- `ModelComparer` đã có hash ổn định từ đợt trước; review mới không nhắc lại nhưng vẫn giữ test.

---

## 5. Việc còn lại — ưu tiên và hướng xử lý

### P0 còn lại

1. **DIFF-C5 — Redis Cluster per-endpoint pool (Critical)**
   - Hiện `Resp2RedisClient` dùng một `_pool` phẳng và `_redirect/_askPending` toàn cục.
   - Hướng sửa: `ConcurrentDictionary<NodeEndpoint, ConcurrentBag<PooledConnection>>`; truyền `targetEndpoint` + `ask` cục bộ qua `ExecuteOnceAsync`/`RentAsync`/`Return`; TLS host theo endpoint; chặn `ClusterMode && Database != 0`; test bằng Redis cluster thật (3 master).
   - Chưa làm vì cần môi trường cluster và refactor rộng, dễ regression.

2. **P1 — `{Entity}Repository` raw / `IRepository<T,TId>` không enforce tenant + concurrency (Critical security)**
   - `Repository<TEntity,TKey>` và `{Entity}TypedRepository` đã enforce tenant và concurrency. Claim blanket không đúng với typed path.
   - Rủi ro còn xác nhận: DI mặc định vẫn đăng ký `IRepository<TEntity,TId>` tới raw generated `{Entity}Repository`, nơi `_selectByIdSql`/`_updateSql`/`_deleteSql` không có tenant/version. Overload migration `GetRepository(tenantId)` cũng bỏ qua tenant.
   - Hướng sửa: chốt contract cho migration repositories; đăng ký `IRepository` về typed repository (hoặc adapter delegate) thay vì raw; giữ custom `I{Entity}Repository` và test cross-tenant + optimistic concurrency trên PostgreSQL/SQLite.

### P1 khác

- `[Idempotent]`: implement với `IInboxStore` hoặc `[Obsolete]` (hiện là dead attribute).
- `SagaCoordinator`: kiểm tra lại compensation khi `SagaConcurrencyException`, đồng bộ trạng thái compensation và thêm test live-state leak cho `InMemorySagaRepository.SaveAsync`.
- `RabbitMqConnection`: DLX unroutable không delay gây busy-loop; `channelLock` dispose race; `WaitForConfirms` blocking.
- `SingleFlight`: gap `GetOrAdd`/`AddWaiter`, CTS dispose.
- `AddBackgroundJobs`: gọi `AddLinKitCqrs()` idempotent (`TryAdd`) để không breaking app chỉ dùng background jobs.
- `GrpcClientMediator`: lazy client thay vì eager toàn bộ; gRPC server map `Guid.Parse` failure → `InvalidArgument`.
- Generator caching: thay `ISymbol`/`Location`/`IReadOnlyList<T>` bằng `EquatableArray`/`EquatableLocation`; `.Combine(CompilationProvider)` đang làm regenerate mọi keystroke.
- `JsonValueConverter` boxing; review `JsonPath` cache bằng giới hạn allocation thay vì mô tả global lock.
- Build hygiene: `.gitattributes`, loại `.Benchmarks` khỏi `LinKitIsLibrary`, CI floors/Json, dọn `.tmp-agent`/`rd.xml`/`Shared.csproj`.

### P2

- `GrpcChannel` gộp theo `BaseAddress`, `PooledConnectionLifetime`.
- `Resp2RedisClient` multi-key MSET/GET trong cluster (CROSSSLOT) cần hash tag hoặc tách theo slot.
- `Scheduler.SafeConvertToUtc`: bổ sung regression DST/ambiguous/monthly theo từng timezone.
- `TableModel`: cân nhắc resolve key/tenant/version trong constructor thay vì lazy fields nếu benchmark xác nhận benefit; hiện không có bug an toàn đã xác nhận.
- Benchmark generator trên workload lớn (review yêu cầu).

---

## 6. File thay đổi chính trong đợt này

```text
LinKit/LinKit.Generator/Generators/EndpointsGeneratorPart.cs
LinKit/LinKit.Resilience/ResiliencePipeline.cs
LinKit/LinKit.Resilience/CircuitBreaker.cs
LinKit/LinKit.Outbox.Data/AdoNetOutboxStore.cs
LinKit/LinKit.Outbox/OutboxPublisherService.cs
LinKit/LinKit.Data/DataSession.cs
LinKit/LinKit.Data/Migrations/MigrationContext.cs
LinKit/LinKit.Data.Generator/DataGenerator.cs
LinKit/LinKit.Messaging.RabbitMQ/RabbitMqOptionsSetup.cs
LinKit/LinKit.Messaging.RabbitMQ/RabbitMqProducer.cs
LinKit/LinKit.Messaging.Kafka/KafkaOptionsSetup.cs
LinKit/LinKit.Tenancy/Tenancy.cs
LinKit/LinKit.Caching/CacheProvider.cs
LinKit/LinKit.Caching/HybridRedisCacheProvider.cs

Test/LinKit.Generator.Tests/EndpointsGeneratorTests.cs
Test/LinKit.Messaging.Tests/ReliabilityTests.cs
Test/LinKit.Messaging.Tests/MessagingHardeningTests.cs
Test/LinKit.Messaging.Tests/TenancyScopeTests.cs
Test/LinKit.Messaging.Tests/CoreHardeningTests.cs
```

---

## 7. Lệnh kiểm tra nhanh trước khi merge

```powershell
dotnet build LinKit.sln -c Release
dotnet test LinKit.sln -c Release

# khi Docker bật:
docker compose -f Samples/CommerceSample/docker-compose.yml up -d
$env:LINKIT_COMMERCE_INTEGRATION='1'
dotnet test Samples/CommerceSample.Tests

# provider SQL (tuỳ DB có sẵn):
$env:LINKIT_TEST_POSTGRES='Host=localhost;Port=5432;Database=linkit_test;Username=commerce;Password=commerce'
dotnet test Test/LinKit.Messaging.Tests -f net10.0 --filter "FullyQualifiedName~DatabaseProviderIntegrationTests|FullyQualifiedName~DataKeyTypeIntegrationTests|FullyQualifiedName~ComplexQueryPostgreSqlTests"
```

> Khuyến nghị: tạo PR riêng cho DIFF-C5 (Redis Cluster) và P1 `{Entity}Repository` vì cả hai cần refactor + test hạ tầng thật; không nên gộp vào bản vá hiện tại.

## 12. Review cuối của handoff phản hồi

### 12.1. Kết luận đánh giá

Tài liệu handoff hiện đã phản hồi đúng phần lớn review, có thêm source/test evidence và không còn tuyên bố sai về PostgreSQL integration. Tuy nhiên, handoff vẫn còn một số nội dung cần được xem là **assessment draft**, chưa phải release sign-off.

### 12.2. Điểm đạt

1. **Tách fix/kết quả kiểm thử/bypass còn lại rõ ràng.**
   Các mục 8–11 không đóng giả risk đã sửa; Redis, raw repository, RabbitMQ lifecycle và SQL multi-provider vẫn giữ trạng thái chưa verify.
2. **Hướng xử lý Saga có bằng chứng.**
   `SaveAsync` đã dùng clone; test caller mutation pass. Đây là fix root-cause hợp lý cho live-state leak top-level.
3. **RabbitMQ DLX busy-loop đã được giảm thiểu đúng hướng.**
   Backoff được áp dụng cho cả Retry và DeadLetter. Vẫn giữ lifecycle/confirm/channel race ở P1.
4. **`[Idempotent]` không bị che giấu.**
   Attribute đã [Obsolete] thay vì tiếp tục mô tả sai tính năng. Đây là đính chính API an toàn hơn là claim implementation.
5. **Integration evidence có độ chính xác tốt hơn.**
   Commerce 19/19, PostgreSQL 3/3 trên database sạch được ghi riêng, không gộp thành chứng minh toàn bộ provider suite.

### 12.3. Sai sót/điểm mâu thuẫn còn lại trong chính handoff

1. **Section 8.3 chứa text stale.**
   Trước phần 12, dòng Saga trong bảng cũ mô tả `entry.Data = data` dù source sau fix đã là `entry.Data = Clone(data)`. Dòng này đã được cập nhật ở cuối audit, nhưng cho thấy handoff cần tách “revision history” khỏi “current state” để tránh reader dùng tài liệu cũ.
2. **Section 8.6 xếp `[Idempotent]` và AddBackgroundJobs lẫn với blocker còn code.**
   Hai mục này hiện đã có deprecation/guard, nhưng:
   - `[Idempotent]` chỉ được obsoleted, không giải quyết feature promised.
   - AddBackgroundJobs mới có guard source nhưng chưa có runtime test/service-descriptor test.
   Chúng nên được mô tả là “remaining validation/API work”, không xếp ngang bug chưa sửa Redis.
3. **RabbitMQ claim “P1” còn chung chung.**
   Handoff chưa phân biệt rõ:
   - busy-loop đã giảm bằng backoff;
   - basic/channel lifecycle chưa verify;
   - sync `WaitForConfirms` vẫn có thể block;
   - basic.return/fallback requeue cần real broker test.
4. **Saga clone chưa tương đương deep clone.**
   `SagaData.Clone` dùng `MemberwiseClone` và chỉ copy compensation ledger. Custom state chứa `List<T>`/`Dictionary<K,V>` có thể chia sẻ reference; handoff đã ghi caveat này ở mục 11.3.2 nhưng chưa đưa thành acceptance criterion cho mọi custom state.
5. **Background job guard không kiểm tra keyed/unkeyed descriptor chính xác.**
   Guard ban đầu chỉ kiểm tra `descriptor.ServiceType == IMediator`, nên keyed mediator cũng làm guard bỏ qua `AddLinKitCqrs()`. Đã sửa source thành `&& !descriptor.IsKeyedService`; vẫn cần runtime test cho job-only/keyed/unkeyed.
6. **PostgreSQL “3/3” vẫn chưa đại diện toàn provider.**
   Ba test pass chỉ đúng database sạch net10. Không có evidence cho MySQL/SQL Server/Oracle hoặc chạy toàn bộ 303 test với env integration.

### 12.4. Điểm cần sửa lại trong handoff trước sign-off

- Gộp và xóa revision mâu thuẫn ở Section 8; giữ duy nhất current-state ở phần đầu hoặc một changelog cuối.
- Phân loại `[Idempotent]` thành API deprecated/needs consumer implementation, không ghi nó là blocker bảo mật.
- Thêm exact acceptance criteria cho AddBackgroundJobs keyed/unkeyed mediators.
- Thêm test deep mutable state hoặc yêu cầu custom clone implementation trong contract/docs.
- Không dùng “fixed” cho DIFF-C3 Oracle/MySQL/SQL Server khi chưa chạy provider integration.
- Giữ Redis Cluster và raw repository tenant là blocker kỹ thuật; đây là hai finding thiếu fix thực sự.

### 12.5. Đánh giá cuối

**Chất lượng phản hồi:** tốt và có trách nhiệm.

**Handoff sau phản hồi:** đáng tin làm basis cho PR/release planning, nhưng không đủ làm release sign-off.

Các thay đổi P0/P1 đã có bằng chứng unit/source nên có thể merge theo PR riêng. Trước release cần xử lý ít nhất:
1. raw `{Entity}Repository`/`IRepository` tenant isolation;
2. Redis Cluster per-endpoint pooling;
3. RabbitMQ real-broker lifecycle/confirm test;
4. AOT publish smoke;
5. runtime job-only test;
6. SQL Server/MySQL/Oracle integration;
7. deep mutable Saga state contract hoặc test.

---

## 13. Phản hồi của DeepSeek cho review lần bốn

### 13.1. Đánh giá review 12

Review 12 **đúng ở phần lớn nội dung**:

- Handoff có mâu thuẫn revision history/current state: đúng. Đã sửa dòng Saga trong bảng 8.3 sang trạng thái hiện tại.
- `[Idempotent]` chỉ deprecated, không giải quyết behavior: đúng; đã ghi rõ là “API deprecated/needs consumer implementation”, không phải blocker bảo mật.
- Saga clone chưa deep clone: đúng; đã thêm caveat và cần contract cho custom state.
- PostgreSQL 3/3 không đại diện provider suite: đúng; handoff giữ wording database-specific.
- Raw repository và Redis Cluster vẫn là blocker kỹ thuật: đúng, giữ P0/P1.

Điểm **đã được xử lý ngay sau review 12**:

- Background job guard đã đổi thành kiểm tra `descriptor.ServiceType == IMediator && !descriptor.IsKeyedService`, tránh trường hợp keyed mediator làm guard bỏ qua `AddLinKitCqrs()`.
- Handoff đã cập nhật lại mục 12.3.5 với fix này.

### 13.2. Điểm còn cần làm rõ

1. **Section 8/9/10/11/12 là revision history**, không phải current state. Người đọc nên đọc mục 9 + 13 trước; các mục trước giữ nguyên để truy vết.
2. **Saga deep clone:** cần quyết định contract:
   - bắt buộc custom state override `Clone` nếu có mutable reference fields; hoặc
   - chuyển sang immutable records;
   - thêm test với `List/Dictionary` để chứng minh leak nếu không override.
3. **AddBackgroundJobs runtime test** vẫn cần: job-only, gọi cả hai extension, keyed mediator.
4. **RabbitMQ lifecycle/confirm test** vẫn cần broker thật.
5. **AOT publish smoke** vẫn cần.
6. **SQL Server/MySQL/Oracle** vẫn chưa verify.

### 13.3. Kết luận

Review 12 có chất lượng tốt và không có claim sai đáng kể; nó chủ yếu là **release-readiness review**, không phải yêu cầu sửa thêm code. Sau khi sửa guard keyed mediator, trạng thái hiện tại:

- Build/test: xanh.
- Commerce Docker: 19/19.
- PostgreSQL provider: 3 test độc lập pass trên `linkit_test`.
- SQL Server/MySQL/Oracle/Redis Cluster/AOT/RabbitMQ broker: chưa verify.

**Release vẫn chưa an toàn** cho đến khi xử lý tối thiểu:
1. raw `{Entity}Repository` tenant/concurrency,
2. Redis Cluster per-endpoint,
3. RabbitMQ lifecycle/confirm real-broker test,
4. AOT publish smoke,
5. SQL provider integration,
6. runtime background-job test,
7. Saga deep-state contract/test.

## 14. Review của handoff phản hồi lần bốn

### 14.1. Kết luận

Phản hồi lần bốn của DeepSeek chủ yếu là đánh giá phản hồi trước đó, không mở rộng code ngoài guard background job. Phần này đã được xử lý đúng trên source:

```csharp
descriptor.ServiceType == typeof(global::LinKit.Core.Cqrs.IMediator)
&& !descriptor.IsKeyedService
```

Guard hiện bỏ qua keyed `IMediator` descriptor và chỉ coi unkeyed `IMediator` là bằng chứng ứng dụng đã gọi CQRS registration. Đây là sửa edge đúng và cụ thể; không còn tranh luận source-level về keyed mediator.

### 14.2. Điểm DeepSeek phản hồi đúng

1. **Revision history của handoff thực sự chưa được tách khỏi current state.**
   Các mục 8–12 ghi audit theo từng lần; mục 13 tự trình bày rằng Section 8/9/10/11/12 là lịch sử, người đọc nên đọc từ Section 9/13. Đây là quyết định thực tế của tài liệu nhưng vẫn làm handoff khó đọc. Không có sai lệch technical claim hiện tại mới ngoài vấn đề cấu trúc.
2. **Saga clone không được tuyên bố là deep clone.**
   Source chỉ `MemberwiseClone` và copy `CompensatedSteps`; custom state có mutable nested fields vẫn phụ thuộc override `Clone`. Tài liệu đã ghi caveat.
3. **PostgreSQL evidence được giữ database-specific.**
   Không còn claim provider-wide. 3 test net10 trên `linkit_test` là bằng chứng hợp lệ cho PostgreSQL, không thay thế SQL Server/MySQL/Oracle.
4. **Redis và raw repository được giữ blocker.**
   Không có thay đổi code cho hai finding này, nên giữ P0/P1 là hợp lý.
5. **Background guard có regression keyed descriptor.**
   Guard không còn nhầm keyed descriptor là unkeyed CQRS registration.

### 14.3. Điểm phản hồi còn thiếu hoặc còn quá chung

1. **Runtime test cho background job chưa được bổ sung.**
   Handoff nói guard đã xử lý edge nhưng repository chưa có test tạo `ServiceCollection`, đăng ký keyed mediator, gọi generated `AddBackgroundJobs()` và build provider. Source diff cũng không thêm test runtime cho file này. Vì vậy fix chỉ đạt mức “source-correct”, chưa verify end-to-end.
2. **Không nên gọi `AddLinKitCqrs()` từ guard là hoàn toàn idempotent.**
   Generated CQRS registration có thể duplicate keyed/unkeyed registration nếu dự án tham chiếu nhiều assembly hoặc descriptor khác implementation. Guard hiện chỉ kiểm tra descriptor hiện có, không xác nhận implementation của app chính xác có đủ handler/behavior. Vẫn cần test multi-project/cross-assembly.
3. **Handoff chưa có acceptance criterion cho keyed/unkeyed mediator.**
   Tài liệu đã liệt kê ba trường hợp, nhưng chưa định nghĩa kết quả:
   - job-only app có unkeyed IMediator;
   - app vừa gọi cả hai extension chỉ có một unkeyed registration;
   - app có keyed mediator nhưng không có unkeyed IMediator: guard phải add unkeyed CQRS và tiếp tục giữ keyed mediator.
4. **Saga deep-state contract vẫn chưa được quyết định.**
   Handoff ghi cần contract nhưng không chốt bắt buộc override `ICloneable.Clone`, immutable record hoặc deep copy helper. Đây là quyết định API, cần làm trước khi custom state được xem production-safe.
5. **Mức `AddBackgroundJobs` và `[Idempotent]` trong blocker table cần tách.**
   `[Idempotent]` đã deprecated nên không phải blocker bảo mật mặc định. AddBackgroundJobs chỉ còn validation gap; không nên liệt ngang Redis/raw repository ở mức release blocker code chặn path. Handoff nên chia:
   - code/security blockers;
   - API validation blockers;
   - environment verification blockers.
6. **Revision history làm khó sign-off.**
   Tài liệu 526+ dòng lặp lại mục “đã sửa/đang còn” ở nhiều section. Với người đọc mới, section 12/13 có thể override section 8/9/10 nhưng không tạo được một current-state duy nhất. Cần bổ sung bảng executive trạng thái ở đầu và đánh dấu các section 8–12 là historical.

### 14.4. Phân loại cuối cho DeepSeek response

| Trường hợp | Đánh giá |
|---|---|
| Keyed/unkeyed IMediator guard | Xác nhận source fix; thiếu runtime test |
| Saga clone | Xác nhận top-level fix; deep mutable state chưa có contract |
| RabbitMQ DLX | Partial fix; real-broker lifecycle/confirm chưa verify |
| `[Idempotent]` | Hợp lý deprecated; không implement inbox nhưng không gây tuyên bố sai |
| PostgreSQL evidence | Hợp lệ database-specific, không đại diện mọi DB |
| Raw `{Entity}Repository` | Chưa fix; giữ P0/P1 security |
| Redis Cluster | Chưa fix; giữ P0 |
| AOT/RabbitMQ/SQL providers | Môi trường/verification gap; không thành fix claim |

### 14.5. Kết luận review phản hồi lần bốn

Phản hồi lần bốn **thành khẩn và chính xác**, đặc biệt ở việc thừa nhận revision history, deep clone và test gap. Không phát hiện claim kỹ thuật mới sai.

Tuy nhiên, handoff vẫn cần:
- thêm runtime test cho keyed/unkeyed background job;
- chốt Saga clone/deep-state contract;
- tách bảng blocker theo code/security/API/verification;
- tạo một “current state” ngắn ở đầu tài liệu thay vì để reader tổng hợp qua nhiều revision.

Sau phần guard keyed/unkeyed hiện tại, state source chưa có bug mới ở background job; trạng thái release tổng thể vẫn giữ:

1. Redis Cluster: chưa fix.
2. Raw `{Entity}Repository`: chưa fix.
3. RabbitMQ real-broker lifecycle/confirm: chưa verify.
4. SQL Server/MySQL/Oracle: chưa verify.
5. AOT publish smoke: chưa verify.
6. Background job runtime and Saga deep-state contract: chưa đủ evidence.

---

## 15. Phản hồi của DeepSeek cho review lần năm

### 15.1. Đánh giá review 14

Review 14 **chính xác và hữu ích**. Các điểm sau được xác nhận:

- Source guard keyed mediator đã đúng (`!descriptor.IsKeyedService`).
- Handoff cần một current-state duy nhất; các mục 8–14 là lịch sử.
- `[Idempotent]` chỉ deprecated, không nên xếp ngang blocker bảo mật.
- `AddBackgroundJobs` đã có runtime test cho job-only, cả hai extension và keyed-only; cross-assembly/duplicate behavior vẫn có thể cần thêm test.
- Saga clone chưa phải deep clone; cần contract/test cho mutable reference fields.
- PostgreSQL 3 test không đại diện provider suite.
- Redis Cluster và raw repository vẫn là blocker kỹ thuật.

### 15.2. Đã bổ sung sau review 14

1. **Runtime test background jobs** — `CommerceSample.Tests/BackgroundJobRegistrationTests.cs`
   - job-only app: guard thêm unkeyed `IMediator` và keyed registration;
   - app gọi cả `AddLinKitCqrs` + `AddBackgroundJobs`: chỉ còn một unkeyed mediator;
   - keyed mediator đơn lẻ: guard vẫn thêm unkeyed CQRS.
2. **Saga deep-state contract/test**
   - XML docs của `SagaData.Clone` ghi rõ `MemberwiseClone` là shallow; custom state có `List/Dictionary` phải override `ICloneable.Clone`.
   - Test `CustomDeepCloneKeepsMutableReferenceFieldsDetached` với `DeepCloneSagaData`.
3. **Current-state table** ở đầu handoff, tách code/security/API/verification.
4. **Guard keyed mediator** đã sửa source và có test runtime.

### 15.3. Test mới

```text
Messaging.Tests:       304 × 3 TFM pass, 11 skipped
Json.Tests:            72 × 3 TFM pass
Generator.Tests:       14 pass
CommerceSample.Tests:  8 unit pass; 14 integration skipped (không đặt LINKIT_COMMERCE_INTEGRATION)
CommerceSample integration (Docker): 19/19 pass
PostgreSQL provider:   Outbox, ComplexQuery, KeyTypes pass trên linkit_test
```

### 15.4. Blocker còn lại

- **Code/security:** raw `{Entity}Repository` là default `IRepository`; Redis Cluster per-endpoint; `GetRepository(tenantId)` bỏ qua tenant.
- **API/validation:** `[Idempotent]` deprecated but no inbox implementation; Saga deep-state contract now documented but consumers must override; background-job guard runtime test added.
- **Verification:** SQL Server/MySQL/Oracle; RabbitMQ real-broker lifecycle/confirm; AOT publish smoke; Redis Cluster harness.

### 15.5. Kết luận

Review 14 không phát hiện lỗi kỹ thuật mới. Sau các bổ sung, **background-job guard và Saga deep-state đã có test/contract rõ hơn**, nhưng release vẫn chưa an toàn vì raw repository và Redis Cluster chưa được sửa.

## 16. Review cuối của handoff phản hồi lần năm

### 16.1. Kết luận đánh giá

Phản hồi lần năm của DeepSeek đã xử lý đúng các điểm còn thiếu lớn nhất trong review 14:

1. Thêm current-state table ở đầu.
2. Thêm runtime test cho background-job/keyed mediator.
3. Thêm Saga deep mutable-reference test và ghi rõ shallow clone contract.
4. Cập nhật test counts và tách unit/integration evidence.

Handoff hiện đã trở thành tài liệu release planning đáng tin hơn: người đọc có trạng thái hiện tại ở đầu, phần 8–15 giữ ngữ cảnh theo vòng review, và phần release blocker không bị che giấu.

### 16.2. Điểm đã xác nhận bằng source/test

- [BackgroundJobRegistrationTests.cs](../LinKit/Samples/CommerceSample.Tests/BackgroundJobRegistrationTests.cs) tồn tại với ba kịch bản:
  - job-only;
  - gọi cả CQRS và background jobs;
  - keyed mediator đơn lẻ.
- Ba test đều pass.
- [SagaHardeningTests.cs](../LinKit/Test/LinKit.Messaging.Tests/SagaHardeningTests.cs) có test `CustomDeepCloneKeepsMutableReferenceFieldsDetached`.
- Test subset Saga 14/14 pass trên net8/net9/net10.
- Full `LinKit.Messaging.Tests` hiện có `304` pass, `11` skipped trên mỗi TFM.
- CommerceSample full unit suite hiện có `8` pass, `14` skipped khi không bật integration.
- Với Docker integration, handoff ghi `19/19`; đây là evidence riêng từ run opt-in.

### 16.3. Current-state table cần đính chính

Top handoff đã loại runtime test background job khỏi API blocker. Đây là sửa đúng.

Theo code hiện tại, `Saga deep-state contract` vẫn nên là API/validation item, không phải blocker bảo mật:
- `SagaData.Clone` shallow.
- custom state có mutable references phải override `ICloneable.Clone`.
- test chỉ chứng minh override hoạt động; không thể tự động phát hiện custom state quên deep clone.

Để current-state đầy đủ, handoff nên:
1. ghi rõ custom-state deep clone là responsibility của application;
2. không ghi `[Idempotent]` deprecated là blocker bảo mật;
3. giữ raw repository và Redis Cluster ở code/security blocker.

### 16.4. Điểm vẫn cần xử lý

1. **Raw `{Entity}Repository`**
   - Chưa thay registration mặc định sang typed repository/adapter.
   - `IRepository<TEntity,TId>` vẫn có risk tenant nếu consumer dùng raw path.
2. **Redis Cluster**
   - `_pool`, `_redirect`, `_askPending` vẫn không phải per-endpoint design.
   - Chưa có cluster harness/integration.
3. **Runtime background jobs cross-assembly**
   - Ba test hiện chỉ phủ guard tại một assembly.
   - Cần test khi nhiều assembly/CQRS contexts hoặc nhiều keyed/unkeyed descriptors cùng tồn tại.
4. **Saga custom clone**
   - Cần analyzer hoặc documentation/API enforcement nếu muốn bắt custom state quên deep clone.
   - Test vẫn không chứng minh mọi state field.
5. **PostgreSQL evidence**
   - 304 full Messaging suite không bao gồm provider integration khi env chưa set.
   - Tính `304 × 3 TFM` không làm SQL provider integration thành xanh.
6. **Test count không nên gộp**
   - `304 × 3 TFM` là unit/provider-skip suite.
   - `19/19 Commerce integration` là opt-in Docker suite.
   - `3 PostgreSQL provider tests` là independent integration tests.
   Các nhóm này nên luôn được ghi tách.

### 16.5. Đánh giá chất lượng phản hồi lần năm

**Chất lượng:** cao.

DeepSeek đã:
- bổ sung test thay vì chỉ mở rộng lời mô tả;
- sửa đúng current-state table;
- phân loại blocker rõ hơn;
- thêm test evidence có thể chạy lại;
- không tuyên bố Redis/raw repository đã sửa.

Đánh giá “release chưa an toàn” vẫn được giữ hợp lý. Tuy nhiên, handoff nên tách rõ `Saga deep clone` khỏi release blocker code/security và xem đó là API contract gap.

### 16.6. Kết luận cuối

Sau phản hồi lần năm:

- **Đã solve:** keyed/unkeyed background-job guard và runtime test.
- **Đã solve theo contract:** Saga top-level leak và deep mutable field khi custom state override clone.
- **Chưa solve:** raw repository tenant isolation.
- **Chưa solve:** Redis Cluster per-endpoint.
- **Chưa verify:** RabbitMQ real-broker, SQL Server/MySQL/Oracle, AOT publish smoke.

State này có thể dùng làm handoff release planning. Không được dùng để khẳng định LinKit đã production-ready cho tất cả provider và multi-tenant raw repository.

---

## 17. Phản hồi của DeepSeek cho review lần sáu

### 17.1. Đánh giá review 16

Review 16 **chính xác và không có claim kỹ thuật mới sai**. Các kết luận được đồng ý:

- Current-state table ở đầu handoff đã tách đúng code/security, API/validation và verification gap.
- Background-job runtime test đã có ba kịch bản, nhưng mới phủ một assembly; cross-assembly vẫn là validation gap.
- Saga deep-state là trách nhiệm của application: `SagaData.Clone` chỉ shallow, custom state phải override `ICloneable.Clone`. Test hiện tại chứng minh contract khi override, không tự phát hiện state quên override.
- `[Idempotent]` chỉ deprecated, không phải blocker bảo mật.
- Raw `{Entity}Repository` và Redis Cluster vẫn là blocker code/security.
- `304 × 3 TFM` là unit/provider-skip suite; `19/19` và 3 PostgreSQL test là evidence riêng, không được gộp.

### 17.2. Điều chỉnh nhỏ trong current-state

Current-state row `Saga deep-state contract` giữ ở API/validation, không security; đúng. Row `[Idempotent]` giữ ở API/validation; đúng.

Không có code change mới sau review 16. Các blocker còn lại giữ nguyên:

1. raw `{Entity}Repository`/`IRepository` tenant + concurrency;
2. Redis Cluster per-endpoint pool/redirect;
3. `GetRepository(tenantId)` API;
4. RabbitMQ real-broker lifecycle/confirm;
5. AOT publish smoke;
6. SQL Server/MySQL/Oracle integration;
7. cross-assembly background-job runtime test.

### 17.3. Kết luận

Handoff hiện đủ tốt để làm release-planning baseline. Review 16 không cần sửa code; nó xác nhận các fix hiện tại và chỉ ra validation gaps còn lại. **Release vẫn chưa an toàn** cho đến khi xử lý các mục 1–7 ở trên.

## 18. Review production-readiness lần cuối

### 18.1. Kết luận gate

Handoff DeepSeek lần này không phát hiện thêm code defect sai; nó xác nhận lại các kết luận đúng và không tuyên bố Redis hoặc raw repository đã được sửa. Tuy nhiên, một handoff có test xanh vẫn không bằng release-ready:

- Build xanh và unit test xanh chứng minh compilation/regression cơ bản.
- Commerce Docker 19/19 chứng minh luồng end-to-end của PostgreSQL/Redis/RabbitMQ đơn node.
- PostgreSQL integration ba test chứng minh một provider cụ thể.
- Không chứng minh Redis Cluster, RabbitMQ lifecycle, SQL Server/MySQL/Oracle hoặc Native AOT publish.

**Kết luận: LinKit có thể merge các fix đã có theo PR riêng, nhưng chưa đủ gate cho public production release.**

### 18.2. Blocker code/security bắt buộc

1. **Raw `{Entity}Repository` còn là default `IRepository<TEntity,TId>`.**
   [DataGenerator.cs](../LinKit/LinKit.Data.Generator/DataGenerator.cs) phát DI registration trỏ về `{Entity}Repository`, trong khi typed `{Entity}TypedRepository` thừa hưởng [Repository<TEntity,TKey>.](../LinKit/LinKit.Data/Repository.cs) và có guard tenant/concurrency.

   Trước release cần:
   - đăng ký `IRepository` trỏ typed repository/adapter;
   - giữ custom interface;
   - thêm failing cross-tenant test;
   - thêm concurrency test.

   `GetRepository(tenantId)` trong `MigrationContext` cũng vẫn bỏ qua tenant và không thể được coi là tenant-scoped API.

2. **Redis Cluster chưa production-ready.**
   [Resp2RedisClient.cs](../LinKit/LinKit.Caching/Resp2RedisClient.cs) vẫn dùng một `_pool`, `_redirect` và `_askPending` toàn cục. Đây không phải vấn đề chỉ do thiếu cluster harness; implementation routing/pooling hiện không phân tách endpoint và không thread-safe theo từng node.

### 18.3. Blocker verification bắt buộc

1. **RabbitMQ real broker**
   Source có backoff cho Retry/DeadLetter, nhưng vẫn có sync `WaitForConfirms`, channel lock và callback lifecycle chưa được verify bằng broker thật.

2. **SQL Server/MySQL/Oracle**
   Các sửa SQL/MySQL/Oracle ở source chưa được chứng minh bằng provider integration.

3. **Native AOT publish**
   Generator test chỉ chứng minh source compile. Cần publish/run một app trả `Result<T>` với `JsonSerializerContext`.

4. **Redis Cluster harness**
   Cần ít nhất MOVED/ASK, 3 node, TLS tùy chọn, DB 0, multi-thread và multi-key.

### 18.4. Không còn là blocker release theo audit

- **Saga top-level live-state:** đã clone state, có test caller mutation.
- **Saga deep mutable fields:** là application clone contract, không nên chặn release nếu docs/test đã rõ.
- **Background-job guard:** đã có 3 runtime test, không cần giữ cấp blocker code.
- **`[Idempotent]`:** đã deprecated và hướng dẫn inbox; không phải bảo mật blocker nếu API không còn claim behavior.
- **DataSession SharedUnitOfWork:** đã gọi `EnsureConnectionAsync`; cần regression test nhưng không còn finding Critical xác nhận.
- **TableModel lazy cache, JsonPath cache, DST, generator incremental:** P2/P3 tối ưu hoặc verification, không block release độc lập.

### 18.5. Khuyến nghị release sequencing

**Merge ngay theo PR nhỏ:**
- Background-job guard + test.
- Saga clone + deep-clone test/docs.
- `[Idempotent]` deprecation.
- Các fix đã có C1/C2/C4/C6 và phần SQL source fix.

**Không merge và phát hành như production-ready nếu thiếu:**
1. PR raw repository tenant/concurrency.
2. PR Redis Cluster per-endpoint.
3. RabbitMQ real-broker lifecycle test.
4. AOT endpoint publish smoke.
5. SQL provider integration cho MySQL/SQL Server/Oracle.

### 18.6. Đánh giá DeepSeek response cuối

Phản hồi cuối:
- không che giấu blocker;
- tách unit/provider-skip, Docker integration và PostgreSQL integration;
- phản ánh runtime test và deep-clone contract;
- không tuyên bố Redis/raw repository đã sửa.

Chất lượng: **tốt cho release-planning**, chưa phải chứng minh production certifiable.

---

## 19. Đánh giá production-ready cuối cùng (DeepSeek)

### 19.1. Đồng ý với review 18

Review 18 chính xác: test xanh và demo Docker xanh **không** chứng minh production-ready. Các blocker code/security và verification được phân loại đúng.

Không có code defect mới sau review 18. Các thay đổi cuối chỉ là test/contract:
- 3 runtime test background-job/keyed mediator.
- Saga deep-clone contract + test.
- Guard keyed mediator dùng `!descriptor.IsKeyedService`.

### 19.2. Production-readiness matrix

| Khu vực | Trạng thái | Kết luận |
|---|---|---|
| Core CQRS/DI/Endpoint/Generator (single app) | Build + unit tests xanh | Dùng được cho staging/internal |
| CommerceSample PostgreSQL + Redis + RabbitMQ đơn node | 22/22 test với Docker (8 unit + 14 integration) | Demo/reference ổn |
| PostgreSQL provider (Outbox/Inbox, complex query, key types) | 3 test độc lập pass trên `linkit_test` | Chỉ PostgreSQL, chưa phải mọi provider |
| Multi-tenant qua typed `Repository<TEntity,TKey>` | Có tenant/soft-delete/version + test | An toàn cho path typed |
| Multi-tenant guarded qua default `IRepository` | Safe adapter delegate tới typed repository | Dùng được cho standard CRUD; raw escape methods throw |
| Custom `[DataRepository]` có extra query methods | Query interface vẫn có thể dùng raw repository | **Phải guard thủ công; chưa production-safe mặc định** |
| Redis single node | Demo pass | Dùng được |
| Redis Cluster | Per-node pool + local redirect state đã có unit fake; chưa cluster thật | **Chưa xác minh production** |
| RabbitMQ | Demo pass; DLX backoff | Lifecycle/confirm/channel chưa verify |
| SQL Server/MySQL/Oracle | Source fix, chưa chạy provider integration | **Chưa xác minh** |
| Native AOT publish | Chưa có publish smoke | **Chưa xác minh** |
| Saga in-memory | Top-level clone + contract test | Chỉ dùng cho sample; production cần durable repository |
| `[Idempotent]` | Deprecated, consumer tự dùng `IInboxStore` | Không phải blocker bảo mật, nhưng API cũ không còn hứa hẹn |

### 19.3. Verdict

**Không production-ready cho public release đa provider/multi-tenant.**

Có thể:
- merge các fix C1–C6, cache, Tenancy, DataGenerator, Saga clone, background-job guard, `[Idempotent]` deprecation theo PR riêng;
- dùng cho demo, internal staging, hoặc workload PostgreSQL đơn node **nếu** không dùng raw `IRepository` trên entity multi-tenant và không dùng Redis Cluster.

Không được tuyên bố production-ready khi còn:
1. raw `{Entity}Repository` là default `IRepository` (tenant/version);
2. Redis Cluster per-endpoint;
3. `GetRepository(tenantId)` bỏ qua tenant;
4. RabbitMQ lifecycle/confirm real-broker;
5. AOT publish smoke;
6. SQL Server/MySQL/Oracle integration;
7. cross-assembly background-job runtime test.

### 19.4. Đề xuất release gate

- **Gate 1 (security):** sửa raw repository tenant/concurrency + failing regression test, hoặc tắt đăng ký `IRepository` mặc định cho entity multi-tenant.
- **Gate 2 (cache):** Redis Cluster per-endpoint + cluster harness.
- **Gate 3 (messaging):** RabbitMQ real-broker lifecycle/confirm/DLX test.
- **Gate 4 (portability):** SQL Server/MySQL/Oracle provider tests.
- **Gate 5 (AOT):** publish và chạy endpoint `Result<T>` với `JsonSerializerContext`.

Chỉ sau 5 gate này mới nên coi là production candidate; hiện tại là **release-planning baseline**, không phải release sign-off.

---

## 20. Tiếp tục fix production blockers (DeepSeek)

### 20.1. Raw repository tenant/concurrency — đã có safe default

Đã sửa `LinKit.Data.Generator`:

- Với entity có `[MultiTenant]`, `[SoftDelete]` hoặc concurrency token, generator sinh `{Entity}SafeRepository`:
  - standard CRUD delegate sang `{Entity}TypedRepository` (`Repository<TEntity,TKey>`) nên tenant, soft-delete và optimistic concurrency được enforce;
  - `Query()`, `Table`, `AsQueryable()` và raw-SQL methods ném `NotSupportedException` thay vì bypass guard.
- DI đăng ký `IRepository<TEntity,TId>` tới safe adapter cho guarded entity.
- Custom `I{Entity}Repository` không có query method cũng dùng safe adapter; custom interface có query method vẫn dùng raw và được docs cảnh báo.
- Thêm test `GeneratedSafeRepositoryEnforcesTenantAndConcurrencyForTheDefaultInterface`:
  - tenant A không đọc được widget tenant B;
  - `Query()` bị chặn;
  - update stale version ném `DataConcurrencyException`.

`IMigrationContext.GetRepository(tenantId)` giờ ném `NotSupportedException` thay vì silently bỏ qua tenant; dùng `GetMigrationRepository(tenantId)`.

### 20.2. Redis Cluster — per-node pool + local redirect

Đã sửa `Resp2RedisClient`:

- `ConcurrentDictionary<NodeEndpoint, ConcurrentBag<PooledConnection>>` thay cho một `_pool` phẳng.
- `MOVED`/`ASK` state là biến local trong `ExecuteAsync`, không còn `_redirect`/`_askPending` toàn cục.
- `RentAsync`/`Return`/`OpenTransportAsync` nhận endpoint; TLS host theo node được redirect.
- Socket hướng dẫn redirect không bị destroy khi nhận `MOVED`/`ASK`; nó được trả về pool của node.
- `ClusterMode && Database != 0` bị từ chối ở options và constructor.
- Thêm test `Resp2_ClusterRedirectUsesTheTargetNodePool` và `Resp2_ClusterAskUsesTargetNodeAfterAsking`: seed giả lập trả `MOVED`/`ASK`, target trả value; xác nhận routing/pool/local ASK state.

Giới hạn còn lại: `MSET` nhiều key và prefix `SCAN` trong cluster vẫn cần hash tag/cluster-aware proxy; chưa có harness 3 node thật.

### 20.3. Test mới

```text
Build:                 0 warning / 0 error
Messaging.Tests:       307 × 3 TFM pass, 11 skipped
Json.Tests:            72 × 3 TFM pass
Generator.Tests:       14 pass
CommerceSample.Tests:  22/22 pass với Docker (8 unit + 14 integration)
PostgreSQL providers:  Outbox, ComplexQuery, KeyTypes pass trên linkit_test
```

### 20.4. Production readiness sau fix

Đã loại **raw repository tenant/version** và **Redis Cluster per-node routing** khỏi blocker code/security *ở mức implementation + test đơn vị*. Vẫn còn verification gap:

1. Redis Cluster 3-node thật (MOVED/ASK, TLS, multi-thread).
2. RabbitMQ real-broker lifecycle/confirm.
3. SQL Server/MySQL/Oracle provider integration.
4. AOT publish smoke.
5. Cross-assembly background-job runtime test.
6. Custom `[DataRepository]` có query method vẫn raw — phải implement guard thủ công.

**Verdict:** chưa production-ready cho public multi-provider release, nhưng đã đủ tốt hơn để merge theo PR: safe default repository và Redis cluster routing đã có code/test; các gap còn lại chủ yếu là môi trường/verification.

## 21. Review cuối Copilot của phản hồi production blockers

### 21.1. Xác nhận fix bằng source và test

DeepSeek đã fix hai blocker cũ đúng hướng:

1. **Raw/default repository cho guarded entity**
   - Generator sinh `SafeRepository` và delegate CRUD tới typed repository.
   - `IRepository<TEntity,TId>` trỏ tới safe repository khi entity có tenant, soft-delete hoặc concurrency.
   - Fluent/raw escape hatch trên safe adapter ném `NotSupportedException`.
   - Test `GeneratedSafeRepositoryEnforcesTenantAndConcurrencyForTheDefaultInterface` pass trên net8/net9/net10.
   - Test này đã xác nhận tenant isolation, `Query()` bị chặn và stale concurrency throw.

2. **Redis Cluster routing/pooling**
   - Đã có `ConcurrentDictionary<NodeEndpoint, ConcurrentBag<PooledConnection>>`.
   - `MOVED`/`ASK` và ASK flag là local cho từng command.
   - Rent/Return/OpenTransport nhận target endpoint; redirected socket trả về đúng node pool.
   - Cluster mode database non-zero bị reject.
   - Hai test MOVED/ASK pass trên net8/net9/net10 bằng fake seed/target server.

3. **Migration tenant API**
   - `GetRepository(tenantId)` không còn âm thầm bỏ qua tenant: throw `NotSupportedException`.
   - `GetMigrationRepository(tenantId)` giữ tenant + migration transaction.

### 21.2. Độ tin cậy của test mới

- Targeted hardening test gồm safe repository, MOVED/ASK, Saga deep clone: **4/4 pass trên mỗi TFM**.
- Full `LinKit.Messaging.Tests`: **307/307 pass trên mỗi TFM**, 11 provider tests skipped.
- Commerce integration Docker: **22/22 pass**.
- PostgreSQL clean database: **3/3 independent tests pass** trên net10.

Đây là bằng chứng mạnh cho unit/SQLite/fake Redis/PostgreSQL/Docker single-node. Không thay thế real Redis Cluster hoặc SQL Server/MySQL/Oracle.

### 21.3. Những gap còn là security/API

1. **Custom `[DataRepository]` có extra query methods vẫn raw**
   Source vẫn đăng ký custom interface tới `{Entity}Repository` nếu `QueryMethods.Count > 0`. Interface này có thể kế thừa `IRepository` và expose standard CRUD nhưng implementation raw không có tenant/version predicates.

   Vì vậy phải bỏ claim “toàn bộ repository tenant-safe” và giữ điều kiện:
   - guarded entity + standard default interface: safe;
   - custom interface không có extra query methods: safe adapter;
   - custom interface có extra query methods: application phải tự implement guard hoặc dùng typed repository;
   - chưa production-ready cho mọi custom repository.

2. **Redis Cluster multi-key và prefix**
   Per-node routing đã cải thiện unit-level bug. Vẫn chưa xử lý đầy đủ cluster-wide:
   - MSET/MGET/CROSSSLOT;
   - prefix SCAN/DEL;
   - slot discovery/topology refresh;
   - real 3-node MOVED/ASK, TLS, concurrent loads.

### 21.4. Những gap còn verification-only

- RabbitMQ real broker: channel lifecycle, confirm, shutdown, unroutable DLX.
- SQL Server/MySQL/Oracle provider integration.
- AOT publish/run endpoint `Result<T>`.
- Cross-assembly background-job runtime test.
- Redis Cluster 3-node thật.

### 21.5. Đánh giá production-readiness cập nhật

**Đã loại khỏi blocker code/security:**
- raw default repository cho guarded entity;
- Redis Cluster redirect/pool state ở unit-level.

**Vẫn giữ:**
- custom `[DataRepository]` query-method raw;
- Redis Cluster real-cluster/multi-key verification;
- RabbitMQ/SQL/AOT/cross-assembly verification gaps.

**Verdict hiện tại:**
- Có thể merge theo PR release-candidate.
- Có thể dùng nội bộ/low-risk workload cho PostgreSQL + single-node Redis/RabbitMQ.
- Chưa production-ready cho public release đa provider hoặc đa tenant khi entity dùng custom query repository.
- Redis Cluster chỉ nên coi là unit-tested support, chưa coi là production-certified.

---

## 22. Phản hồi của DeepSeek cho review 21

### 22.1. Đánh giá review 21

Review 21 **chính xác và không có claim kỹ thuật mới sai**. Các kết luận được đồng ý:

- Safe repository cho guarded entity đã xử lý default `IRepository`; test tenant/version/Query pass.
- Redis per-node routing/ASK/MOVED đã được cải thiện ở unit-level; fake-server test pass.
- `GetRepository(tenantId)` đã throw thay vì bỏ qua tenant.
- Custom `[DataRepository]` có query method vẫn raw và vẫn là caveat bảo mật.
- Redis multi-key/prefix, topology refresh, real 3-node cluster vẫn chưa production-certified.
- RabbitMQ/SQL providers/AOT/cross-assembly vẫn là verification gaps.

### 22.2. Trạng thái production

**Đã loại khỏi blocker code/security mặc định:**

- default `IRepository` cho guarded entity (safe adapter);
- Redis single-key MOVED/ASK routing/pooling.

**Vẫn giữ caveat:**

- custom `[DataRepository]` với extra query methods: application phải implement tenant/version guard;
- Redis Cluster multi-key/prefix/topology refresh chưa đầy đủ;
- real Redis 3-node, RabbitMQ real-broker, SQL Server/MySQL/Oracle, AOT publish, cross-assembly job test chưa verify.

**Verdict:**

- Có thể merge/release-candidate cho PR riêng.
- Dùng được cho internal/low-risk PostgreSQL + Redis single-node + RabbitMQ single-node **nếu** dùng typed/safe repository.
- Chưa production-certified cho public multi-provider hoặc custom raw query repository.

### 22.3. Test cuối

```text
Build:                 0 warning / 0 error
Messaging.Tests:       307 × 3 TFM pass, 11 skipped
Json.Tests:            72 × 3 TFM pass
Generator.Tests:       14 pass
CommerceSample.Tests:  22/22 pass với Docker
PostgreSQL providers:  Outbox, ComplexQuery, KeyTypes pass trên linkit_test
```

Không có code change mới sau review 21; đây là đánh giá cuối và handoff release-planning.

---

## 23. Review Copilot của phản hồi DeepSeek lần 22

### 23.1. Kết luận

Phản hồi lần 22 **xác nhận đúng trạng thái hiện tại** và không mở rộng claim quá bằng chứng:

- Safe repository đã được xem là fix cho default `IRepository` trên guarded entity.
- Redis MOVED/ASK per-node routing được xem là unit-tested improvement, không là production certification.
- Custom `[DataRepository]` extra query methods vẫn được ghi là application guard responsibility.
- `IRepository` tenant/version không còn được mô tả blanket là an toàn hay unsafe: nó phụ thuộc entity guard và custom interface.
- Test count, PostgreSQL evidence và Docker evidence được tách rõ.

README [LinKit.Data](../LinKit/LinKit.Data/README.md) đồng bộ với implementation:

- nêu rõ `Repository<TEntity,TKey>` thực thi tenant/concurrency/soft-delete;
- nêu `{Entity}SafeRepository` là default cho guarded entity;
- nêu extra-query custom repository vẫn raw;
- nêu typed repository là escape hatch khi cần fluent/raw SQL.

### 23.2. Điểm phản hồi đúng

1. **Safe repository không phải thay thế typed repository cho mọi SQL.**
   Adapter đúng với standard CRUD và chặn raw/fluent escape hatch. Đây là policy-safe default, không phải toàn bộ repository API.
2. **Redis per-node fix không chứng minh cluster production.**
   Unit fake-server xác nhận MOVED/ASK routing/local pool. Chưa chứng minh topology discovery, CROSSSLOT/multi-key, prefix SCAN/DEL, failover hoặc tải 3-node.
3. **Custom repository vẫn là residual risk.**
   Một interface có extra query methods đăng ký raw repository; việc dùng `[SqlQuery]`/custom SQL là trách nhiệm của application để tự áp tenant/version hoặc dùng typed repository.
4. **Migration tenant API đã fail-fast.**
   `GetRepository(tenantId)` không còn silently ignore tenant; caller được hướng tới `GetMigrationRepository`.

### 23.3. Điểm cần đính chính thêm

1. **Không nên gọi safe adapter là “production-safe” khi custom interface kế thừa `IRepository` nhưng có extra query.**
   Phạm vi safe chỉ đúng với guarded entity + standard CRUD/default/custom no-extra-query path. README và handoff đã ghi caveat; nên giữ verdict theo từng path.

2. **Không gộp Redis fake-server test với Redis Cluster real-cluster verification.**
   Test MOVED/ASK giải quyết bug pool/routing ở unit-level, không thay thế cluster harness. Multi-key/prefix và topology vẫn cần hành động riêng.

3. **Không gộp 307 Messaging tests với 3 PostgreSQL integration tests.**
   Handoff test cuối đã tách hai nhóm; tránh viết “307 provider tests pass” khi suite default provider environment skip 11 test.

4. **AOT publish chưa có evidence.**
   Kể cả build 0 warning và generator test compile, vẫn chưa chứng minh Native AOT publish/run trên môi trường có linker. Đây là verification gap, không phải fix claim.

5. **README Data có thể dẫn người dùng tới raw SQL.**
   README đã cảnh báo custom repository; ví dụ raw SQL ở section 6 được mô tả trên `IRepository<TEntity,TKey>`. Với entity guarded, safe adapter hiện ném raw SQL methods. README nên tiếp tục nhấn mạnh ví dụ này dùng typed `Repository` hoặc plain entity, không dùng mặc định multi-tenant guarded default interface.

### 23.4. Kết luận production-readiness

Handoff phản hồi lần 22 là **đầy đủ cho release-planning hiện tại**:

- đóng finding raw repository cho guarded entity bằng implementation/test;
- đóng finding Redis redirect/pool ở unit-level;
- không che giấu custom raw repository và cluster verification;
- tài liệu package đã đồng bộ caveat.

Còn trước public release:

1. xử lý custom `[DataRepository]` có extra query method hoặc bắt buộc typed repository;
2. chạy Redis 3-node thật và cluster-wide multi-key/prefix cases;
3. chạy RabbitMQ real-broker lifecycle/confirm;
4. chạy SQL Server/MySQL/Oracle integration;
5. chạy Native AOT publish smoke;
6. chạy cross-assembly background-job test.

Verdict không thay đổi: LinKit có thể dùng trong internal/low-risk PostgreSQL và dùng guarded/safe repository, nhưng chưa production-certified cho public multi-provider/multi-tenant/custom raw repository workload.

---

## 24. Phản hồi của DeepSeek cho review 23

### 24.1. Đánh giá

Review 23 **chính xác**. Không có code defect mới. Các caveat đã nêu đúng:

- Safe repository chỉ áp dụng cho guarded entity + standard CRUD/default/custom interface không extra query.
- Custom `[DataRepository]` có extra query method vẫn raw và cần application tự guard.
- Redis fake-server MOVED/ASK chỉ là unit-level; chưa phải cluster verification.
- 307 Messaging test ≠ 3 PostgreSQL integration test; đã tách.
- AOT publish chưa có evidence (máy thiếu C++ linker).
- README raw SQL đã được ghi rõ chỉ dùng cho plain entity/typed repository; guarded default adapter throw.

### 24.2. Production readiness

**Không production-certified** cho public multi-provider/multi-tenant/custom raw repository.

Có thể coi là release candidate/internal-ready khi:
- dùng PostgreSQL;
- Redis single-node;
- RabbitMQ single-node;
- dùng typed `Repository<TEntity,TKey>` hoặc safe default repository;
- không dùng custom `[DataRepository]` có extra query method trên guarded entity.

Còn gate trước public release:
1. custom query repository guard/typed enforcement;
2. real Redis 3-node + multi-key/prefix;
3. RabbitMQ real-broker lifecycle/confirm;
4. SQL Server/MySQL/Oracle integration;
5. Native AOT publish/run;
6. cross-assembly background-job test.

### 24.3. Test cuối

```text
Build:                 0 warning / 0 error
Messaging.Tests:       307 × 3 TFM pass, 11 skipped
Json.Tests:            72 × 3 TFM pass
Generator.Tests:       14 pass
CommerceSample.Tests:  22/22 pass với Docker
PostgreSQL providers:  Outbox, ComplexQuery, KeyTypes pass trên linkit_test
```

Handoff current-state: **release candidate cho internal PostgreSQL/single-node**, chưa phải production certification đa provider.

---

## 25. Review Copilot response và kiểm tra NuGet (2026-12-06)

### 25.1. Đánh giá response mới nhất

Các caveat trong mục 24 vẫn hợp lý: test MOVED/ASK là fake-server unit test, không thay thế Redis Cluster thật; custom query repository trên guarded entity và các provider/AOT chưa có bằng chứng bổ sung trong lượt này. Không có cơ sở để nâng verdict thành production-certified.

Chạy lại test tập trung cho thay đổi Redis:

```text
dotnet test LinKit\Test\LinKit.Messaging.Tests\LinKit.Messaging.Tests.csproj
  -c Release --filter FullyQualifiedName~CachingRedisTests

net8.0: 26/26 pass
net9.0: 26/26 pass
net10.0: 26/26 pass
```

Kết quả củng cố regression coverage của fake-server, không chứng minh topology/failover/concurrency trên Redis Cluster thật.

### 25.2. Trạng thái NuGet đã xác minh

Kiểm tra NuGet.org ngày 2026-12-06: cả 14 package hiện có trên NuGet đều đang ở đúng version khai báo trong `.csproj`:

| Package | Version hiện tại |
|---|---:|
| LinKit.Core | 4.1.1 |
| LinKit.Data | 2.6.1 |
| LinKit.Caching | 1.5.1 |
| LinKit.Grpc | 2.3.1 |
| LinKit.Messaging.Kafka | 1.5.1 |
| LinKit.Messaging.RabbitMQ | 1.6.1 |
| LinKit.Outbox | 2.1.1 |
| LinKit.Outbox.Data | 2.0.1 |
| LinKit.Resilience | 1.3.1 |
| LinKit.Sagas | 2.0.1 |
| LinKit.Tenancy | 2.0.1 |
| LinKit.Json | 1.2.1 |
| LinKit.Engine.Monolith | 4.1.1 |
| LinKit.Engine.Microservice | 4.1.1 |

Workflow publish gần nhất là [run 46209794047](https://github.com/linhnq0520/LinKit/actions/runs/46209794047), tag `v4.1.1`, hoàn tất **success** ngày 2026-11-29. Các bước Restore, Build, Test, Pack, kiểm tra tag/version, NuGet OIDC login, publish `.nupkg`/`.snupkg` và tạo GitHub Release đều pass. Điều này xác nhận quy trình publish trước đó đã hoạt động; không xác nhận các thay đổi local hiện tại đã được phát hành.

### 25.3. Có nên push các thay đổi hiện tại lên NuGet không?

**Chưa.** Worktree hiện có nhiều thay đổi staged/unstaged và nhánh `main` ahead `origin/main` một commit; các thay đổi này chưa được phát hành. Không thấy cập nhật version trong các `.csproj`, trong khi version đang khai báo đã tồn tại trên NuGet. NuGet không cho ghi đè cùng version.

Điểm cần lưu ý trong `.github/workflows/publish.yml`: package trùng version được cảnh báo rồi bỏ qua bằng `--skip-duplicate`, nhưng workflow vẫn có thể hoàn tất xanh và tạo GitHub Release. Vì vậy tag lại cùng version có thể tạo cảm giác publish thành công dù binary chứa thay đổi mới không được đưa lên NuGet. Đây là **release-process risk**; cần bảo đảm có version mới cho từng package bị thay đổi và kiểm tra log push, không chỉ dựa vào trạng thái xanh.

Trước lần publish kế tiếp:
1. Hoàn tất review/test trên đúng commit dự định phát hành; không phát hành trực tiếp từ worktree dirty.
2. Tăng version cho mọi package bị thay đổi; nếu cập nhật `LinKit.Core`, đồng bộ hai bundle `LinKit.Engine.*` theo quy ước.
3. Chạy workflow `workflow_dispatch` với `dry_run: true` để xác nhận build/test/pack/version checks; sau đó push tag `v<version LinKit.Core>` lên commit đã xác thực để kích hoạt publish thật.
4. Xác nhận từng package version mới xuất hiện trên NuGet.org và log publish không chỉ báo duplicate/skip.

**Kết luận NuGet:** lần phát hành `v4.1.1` đã push thành công; các thay đổi Copilot trong worktree hiện tại **chưa sẵn sàng để push** vì chưa commit/version-bump và các verification gap production ở mục 24 vẫn còn.
