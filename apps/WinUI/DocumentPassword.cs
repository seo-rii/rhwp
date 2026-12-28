namespace Rhwp.WinUI;

internal enum PasswordFailure { Required, Wrong }

/// <summary>암호가 걸린 문서를 열 때 엔진이 돌려주는 실패를 구분한다.</summary>
internal static class DocumentPassword
{
    // 엔진은 두 경우를 같은 오류 코드로 돌려주므로 설명으로 가른다. PDF는 고정된 코드 이름이 설명에 들어 있다.
    private static readonly (string Marker, PasswordFailure Failure)[] failures =
    [
        ("PDF_PASSWORD_REQUIRED", PasswordFailure.Required),
        ("PDF_PASSWORD_INVALID", PasswordFailure.Wrong),
        ("비밀번호가 필요한 암호 문서", PasswordFailure.Required),
        ("비밀번호가 일치하지 않거나", PasswordFailure.Wrong),
    ];

    public static PasswordFailure? Classify(Exception error)
    {
        foreach ((string marker, PasswordFailure failure) in failures)
        {
            if (error.Message.Contains(marker, StringComparison.Ordinal))
                return failure;
        }
        return null;
    }

    /// <summary>
    /// 다시 물을지, 묻는다면 창에 무엇이라고 적을지. 암호를 줬는데도 필요하다고 하면 그 형식은
    /// 암호를 풀 수 없으므로 더 묻지 않는다.
    /// </summary>
    public static bool AskAgain(PasswordFailure failure, bool supplied, out string? notice)
    {
        notice = failure == PasswordFailure.Wrong ? "암호가 맞지 않습니다. 다시 입력하세요." : null;
        return failure == PasswordFailure.Wrong || !supplied;
    }
}
