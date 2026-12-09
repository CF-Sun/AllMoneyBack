namespace AllMoneyBack.Core.Errors;

/// <summary>SA 規格書 6.1 錯誤碼</summary>
public static class ErrorCodes
{
    public const string AuthRequired = "AUTH_REQUIRED";
    public const string AccountNotActive = "ACCOUNT_NOT_ACTIVE";
    public const string Forbidden = "FORBIDDEN";
    public const string NotOwner = "NOT_OWNER";
    public const string NotFound = "NOT_FOUND";
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string LookupInactiveOrTypeMismatch = "LOOKUP_INACTIVE_OR_TYPE_MISMATCH";
    public const string LastActiveMainCategory = "LAST_ACTIVE_MAIN_CATEGORY"; // [調整] 取代 LAST_ACTIVE_METHOD
    public const string SubcategoryMismatch = "SUBCATEGORY_MISMATCH"; // [新增]
    public const string CannotChangeSelf = "CANNOT_CHANGE_SELF";
    public const string DuplicateName = "DUPLICATE_NAME";
    public const string LookupInUse = "LOOKUP_IN_USE";
    public const string ConcurrencyConflict = "CONCURRENCY_CONFLICT";
    public const string InvalidStateTransition = "INVALID_STATE_TRANSITION";
    public const string RateLimited = "RATE_LIMITED"; // [新增] SA 15.5
    public const string JobRunning = "JOB_RUNNING"; // [新增] SA 15.5
    public const string AccountInvalid = "ACCOUNT_INVALID"; // [新增] V004 子帳戶
    public const string AccountInactive = "ACCOUNT_INACTIVE";
    public const string AccountIsDefault = "ACCOUNT_IS_DEFAULT";
    public const string LastActiveAccount = "LAST_ACTIVE_ACCOUNT";
    public const string AccountInUse = "ACCOUNT_IN_USE";
    public const string ConfirmTextMismatch = "CONFIRM_TEXT_MISMATCH"; // [新增] 自行刪除帳號（隱私權政策與刪除帳號 SA 4.0）
    public const string OwnerCannotDelete = "OWNER_CANNOT_DELETE";
    public const string ServiceBusy = "SERVICE_BUSY";
    public const string TransferSameAccount = "TRANSFER_SAME_ACCOUNT"; // [新增] 帳戶餘額與轉帳 SA 4.0
    public const string TransferFeeLocked = "TRANSFER_FEE_LOCKED";
    public const string OtherCategoryMissing = "OTHER_CATEGORY_MISSING";
    public const string BalanceChanged = "BALANCE_CHANGED";
    public const string ReconcileDiffTooLarge = "RECONCILE_DIFF_TOO_LARGE";
    public const string RecurringLimit = "RECURRING_LIMIT"; // [新增] 固定收支 SA 4.0
    public const string RecurringEnded = "RECURRING_ENDED";
}

/// <summary>業務錯誤，由 Web 層轉為 { code, message, traceId } 回應</summary>
public class AppException(string code, int httpStatus, string message, IReadOnlyDictionary<string, string>? errors = null)
    : Exception(message)
{
    public string Code { get; } = code;
    public int HttpStatus { get; } = httpStatus;
    public IReadOnlyDictionary<string, string>? Errors { get; } = errors;

    public static AppException NotFound(string message = "找不到該筆紀錄") => new(ErrorCodes.NotFound, 404, message);
    public static AppException NotOwner() => new(ErrorCodes.NotOwner, 403, "只能修改或刪除自己的紀錄");
    public static AppException Forbidden() => new(ErrorCodes.Forbidden, 403, "你沒有此功能的權限");

    public static AppException Validation(string message, IReadOnlyDictionary<string, string>? errors = null)
        => new(ErrorCodes.ValidationFailed, 400, message, errors);

    public static AppException LookupInvalid(string message = "主分類或子分類已停用，或與形式不符")
        => new(ErrorCodes.LookupInactiveOrTypeMismatch, 422, message);

    public static AppException SubcategoryMismatch() => new(ErrorCodes.SubcategoryMismatch, 422, "子分類不屬於所選的主分類");

    /// <summary>[新增] 紀錄指定的帳戶不存在或不屬於自己（不透露別人的帳戶是否存在，SA 4.2）</summary>
    public static AppException AccountInvalid() => new(ErrorCodes.AccountInvalid, 422, "帳戶不存在或不屬於你");

    public static AppException AccountInactive(string message = "帳戶已停用，請選擇其他帳戶") => new(ErrorCodes.AccountInactive, 422, message);

    public static AppException Concurrency() => new(ErrorCodes.ConcurrencyConflict, 409, "資料已被其他人修改，請重新整理後再試");
}
