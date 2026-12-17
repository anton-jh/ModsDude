namespace ModsDude.Client.Core.ModsDudeServer.Generated;

public partial class ApiException<TResult>
{
    /// <summary>
    /// Names the problem the server answered with, which the generated text leaves out. Not its detail,
    /// which can quote what the request carried.
    /// </summary>
    public override string ToString()
    {
        return Result is CustomProblemDetails problem
            ? $"Problem: {problem.Type} ({problem.Title})\n{base.ToString()}"
            : base.ToString();
    }
}
