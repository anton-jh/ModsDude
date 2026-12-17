using ModsDude.Client.Core.ModsDudeServer.Generated;

namespace ModsDude.Client.Core.Tests.ModsDudeServer;

public class ApiExceptionTests
{
    [Fact]
    public void The_text_names_the_problem_but_not_its_detail()
    {
        var text = Exception(new CustomProblemDetails
        {
            Type = ProblemType.BatchTooLarge,
            Title = "Too many items in one request",
            Detail = "secret-code"
        }).ToString();

        Assert.Contains("BatchTooLarge (Too many items in one request)", text);
        Assert.Contains("Status: 400", text);
        Assert.DoesNotContain("secret-code", text);
    }

    [Fact]
    public void The_problem_is_named_where_the_exception_is_an_inner_one()
    {
        var outer = new InvalidOperationException("outer", Exception(new CustomProblemDetails { Type = ProblemType.BatchTooLarge }));

        Assert.Contains("BatchTooLarge", outer.ToString());
    }

    [Fact]
    public void A_result_that_is_not_a_problem_leaves_the_text_alone()
    {
        Assert.DoesNotContain("Problem:", Exception("something else").ToString());
    }


    private static ApiException<TResult> Exception<TResult>(TResult result)
        => new("A server side error occurred.", 400, "", new Dictionary<string, IEnumerable<string>>(), result, null);
}
