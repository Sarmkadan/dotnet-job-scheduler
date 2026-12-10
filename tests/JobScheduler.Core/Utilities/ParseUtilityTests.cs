using System;
using Xunit;

namespace JobScheduler.Core.Utilities.Tests;

public class ParseUtilityTests
{
    public enum TestEnum
    {
        Value1,
        Value2,
        Value3
    }

    [Fact]
    public void TryParseEnumIgnoreCase_ValidString_ReturnsTrueAndCorrectValue()
    {
        // Arrange
        string input = "value2";

        // Act
        bool result = ParseUtility.TryParseEnumIgnoreCase(input, out TestEnum output);

        // Assert
        Assert.True(result);
        Assert.Equal(TestEnum.Value2, output);
    }

    [Fact]
    public void TryParseEnumIgnoreCase_ValidStringWithDifferentCase_ReturnsTrueAndCorrectValue()
    {
        // Arrange
        string input = "VALUE2";

        // Act
        bool result = ParseUtility.TryParseEnumIgnoreCase(input, out TestEnum output);

        // Assert
        Assert.True(result);
        Assert.Equal(TestEnum.Value2, output);
    }

    [Fact]
    public void TryParseEnumIgnoreCase_ValidNumericString_ReturnsTrueAndCorrectValue()
    {
        // Arrange
        string input = "1";

        // Act
        bool result = ParseUtility.TryParseEnumIgnoreCase(input, out TestEnum output);

        // Assert
        Assert.True(result);
        Assert.Equal(TestEnum.Value1, output);
    }

    [Fact]
    public void TryParseEnumIgnoreCase_InvalidString_ReturnsFalseAndDefaultValue()
    {
        // Arrange
        string input = "invalid";

        // Act
        bool result = ParseUtility.TryParseEnumIgnoreCase(input, out TestEnum output);

        // Assert
        Assert.False(result);
        Assert.Equal(default(TestEnum), output);
    }

    [Fact]
    public void TryParseEnumIgnoreCase_NullString_ReturnsFalseAndDefaultValue()
    {
        // Arrange
        string input = null;

        // Act
        bool result = ParseUtility.TryParseEnumIgnoreCase(input, out TestEnum output);

        // Assert
        Assert.False(result);
        Assert.Equal(default(TestEnum), output);
    }

    [Fact]
    public void TryParseEnumIgnoreCase_EmptyString_ReturnsFalseAndDefaultValue()
    {
        // Arrange
        string input = string.Empty;

        // Act
        bool result = ParseUtility.TryParseEnumIgnoreCase(input, out TestEnum output);

        // Assert
        Assert.False(result);
        Assert.Equal(default(TestEnum), output);
    }

    [Fact]
    public void TryParseEnumIgnoreCase_WhitespaceString_ReturnsFalseAndDefaultValue()
    {
        // Arrange
        string input = "   ";

        // Act
        bool result = ParseUtility.TryParseEnumIgnoreCase(input, out TestEnum output);

        // Assert
        Assert.False(result);
        Assert.Equal(default(TestEnum), output);
    }
}
