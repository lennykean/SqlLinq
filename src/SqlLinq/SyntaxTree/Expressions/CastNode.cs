using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq.Expressions;

namespace SqlLinq.SyntaxTree.Expressions
{
    [SyntaxNode(RuleConstants.RULE_CAST_CAST_LPAREN_AS_ID_RPAREN)]
    internal sealed class CastNode : ExpressionNode
    {
        private static readonly Dictionary<string, Type> Types = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase)
        {
            ["BIGINT"] = typeof(long),
            ["INTEGER"] = typeof(int),
            ["INT"] = typeof(int),
            ["SMALLINT"] = typeof(short),
            ["REAL"] = typeof(float),
            ["FLOAT"] = typeof(double),
            ["DOUBLE"] = typeof(double),
            ["DECIMAL"] = typeof(decimal),
            ["VARCHAR"] = typeof(string),
        };

        internal override Expression CreateExpression(ParameterExpression sourceData, ParameterExpression param)
        {
            var name = GetTerminal("Id");
            if (!Types.TryGetValue(name.Text, out var type))
            {
                throw new SqlException(string.Format(CultureInfo.CurrentCulture, "CAST can't convert to {0} because it isn't one of the types: {1}.", name.Text, string.Join(", ", Types.Keys)), SqlErrorKind.UnknownName, name.Start, name.Length);
            }

            var value = CreateChildExpression(sourceData, param, 2);
            var lifted = type.Lifted(typeof(object));
            if (value.Type != typeof(object) && value.Type != typeof(string) && type != typeof(string))
            {
                return Compiled(() => Expression.ConvertChecked(value, lifted));
            }

            return Expression.Convert(Expression.Call(new Func<object, Type, object>(Cast).Method, Expression.Convert(value, typeof(object)), Expression.Constant(type)), lifted);
        }

        private static object Cast(object value, Type type)
        {
            if (value == null)
            {
                return null;
            }

            if (type == typeof(string))
            {
                return Convert.ToString(value, CultureInfo.InvariantCulture);
            }

            var whole = type == typeof(long) || type == typeof(int) || type == typeof(short);
            if (whole && value is decimal number)
            {
                value = decimal.Truncate(number);
            }
            else if (whole && (value is double || value is float))
            {
                value = Math.Truncate(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            }

            return Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
        }
    }
}
