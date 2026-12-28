namespace server.Modules.Content.Domain;

/// <summary>Loại nội dung (ADR-015 §2). Lưu DB: news | solution | training | resource | glossary | page.</summary>
internal enum PostType
{
    News,
    Solution,
    Training,
    Resource,
    Glossary,
    Page,
}

/// <summary>
/// draft | pending_review | published | archived. Bài hiển thị công khai khi <c>status = 'published' AND published_at &lt;= now()</c>
/// ⇒ bài do AI tạo (<c>pending_review</c>) luôn nằm trong hàng chờ kiểm duyệt, không bao giờ tự lộ ra trang công khai.
/// </summary>
internal enum PostStatus
{
    Draft,
    PendingReview,
    Published,
    Archived,
}

/// <summary>Nguồn khởi tạo bài viết: manual (biên tập viên) | ai_daily (Gemini lịch hằng ngày) | ai_api (API tích hợp ngoài).</summary>
internal enum PostSource
{
    Manual,
    AiDaily,
    AiApi,
}

/// <summary>Trạng thái chủ đề/từ khoá trong hàng đợi AI hằng ngày: queued | generating | completed | failed.</summary>
internal enum AiTopicStatus
{
    Queued,
    Generating,
    Completed,
    Failed,
}

/// <summary>Hình thức khoá học: online | offline | hybrid.</summary>
internal enum CourseFormat
{
    Online,
    Offline,
    Hybrid,
}

/// <summary>Trạng thái lịch khai giảng: open | full | closed.</summary>
internal enum CourseSessionStatus
{
    Open,
    Full,
    Closed,
}

/// <summary>Loại đăng ký: consultation (tư vấn) | course (khoá học).</summary>
internal enum LeadKind
{
    Consultation,
    Course,
}

/// <summary>Trạng thái xử lý lead: new | contacted | closed.</summary>
internal enum LeadStatus
{
    New,
    Contacted,
    Closed,
}
