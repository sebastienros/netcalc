namespace NetCalc;

/// <summary>
/// Exception thrown when a mathematical expression fails to parse.
/// </summary>
public sealed class MathParseException : FormatException
{
    public string Expression { get; }
    public int Offset { get; }
    public int Line { get; }
    public int Column { get; }

    public MathParseException(string message, string expression, int offset, int line, int column)
        : base(message)
    {
        Expression = expression;
        Offset = offset;
        Line = line;
        Column = column;
    }
}

/// <summary>
/// Exception thrown when a parsed mathematical expression cannot be compiled or invoked due to
/// invalid arguments, missing variables/functions, or arity mismatches.
/// </summary>
public sealed class MathEvaluationException : InvalidOperationException
{
    public MathEvaluationException(string message) : base(message)
    {
    }

    public MathEvaluationException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
