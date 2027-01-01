namespace NetCalc.Ast;

public enum UnaryOp : byte
{
    Negate,
    Not,
}

public enum BinaryOp : byte
{
    Add,
    Subtract,
    Multiply,
    Divide,
    Modulo,
    Power,
    Equal,
    NotEqual,
    Less,
    LessOrEqual,
    Greater,
    GreaterOrEqual,
    In,
    And,
    Xor,
    Or,
    NullCoalesce,
}

public abstract class MathNode
{
    internal MathNode()
    {
    }
}

public sealed class NumberLiteralNode(double value) : MathNode
{
    public double Value { get; } = value;
}

public sealed class IntegerLiteralNode(long value) : MathNode
{
    public long Value { get; } = value;
}

public sealed class BooleanLiteralNode(bool value) : MathNode
{
    public static BooleanLiteralNode True { get; } = new(true);
    public static BooleanLiteralNode False { get; } = new(false);

    public bool Value { get; } = value;
}

public sealed class StringLiteralNode(string value) : MathNode
{
    public string Value { get; } = value;
}

public sealed class NullLiteralNode : MathNode
{
    public static NullLiteralNode Instance { get; } = new();
    private NullLiteralNode() { }
}

internal sealed class ConstantValueNode(CalcValue value) : MathNode
{
    public CalcValue Value { get; } = value;
}

public sealed class VariableNode(string name) : MathNode
{
    public string Name { get; } = name;
}

public sealed class UnaryNode(UnaryOp op, MathNode operand) : MathNode
{
    public UnaryOp Op { get; } = op;
    public MathNode Operand { get; } = operand;
}

public sealed class BinaryNode(BinaryOp op, MathNode left, MathNode right) : MathNode
{
    public BinaryOp Op { get; } = op;
    public MathNode Left { get; } = left;
    public MathNode Right { get; } = right;
}

public sealed class TernaryNode(MathNode condition, MathNode whenTrue, MathNode whenFalse) : MathNode
{
    public MathNode Condition { get; } = condition;
    public MathNode WhenTrue { get; } = whenTrue;
    public MathNode WhenFalse { get; } = whenFalse;
}

public sealed class CallNode(string name, MathNode[] arguments) : MathNode
{
    public string Name { get; } = name;
    public MathNode[] Arguments { get; } = arguments;
}

public sealed class MemberAccessNode(MathNode target, string memberName) : MathNode
{
    public MathNode Target { get; } = target;
    public string MemberName { get; } = memberName;

    internal bool TryGetDottedPath(out string path)
    {
        if (Target is VariableNode v)
        {
            path = string.Concat(v.Name, ".", MemberName);
            return true;
        }

        if (Target is MemberAccessNode nested && nested.TryGetDottedPath(out var prefix))
        {
            path = string.Concat(prefix, ".", MemberName);
            return true;
        }

        path = string.Empty;
        return false;
    }
}
