using Autopilot.Core.Knowledge;

namespace Autopilot.Web;

/// <summary>Request body of PUT /kb/project-skill. Version is the one GET returned, empty when there was no skill.</summary>
public sealed record ProjectSkillBody(string? Text, string? Version);

/// <summary>The project skill on the Knowledge page. Empty text removes it.</summary>
public static class ProjectSkillPage
{
    public static object Get(ProjectScope scope) => Shape(scope, ProjectSkill.Read(scope.Project.RepositoryFolder, scope.DataFolder));

    public static object Save(ProjectScope scope, ProjectSkillBody body)
    {
        try
        {
            return Shape(scope, ProjectSkill.Save(scope.Project.RepositoryFolder, scope.DataFolder, body.Text, body.Version));
        }
        catch (ProjectSkillException e)
        {
            throw e.Conflict ? new ConflictException(e.Message) : new ArgumentException(e.Message);
        }
    }

    private static object Shape(ProjectScope scope, ProjectSkillDocument? skill) => new
    {
        exists = skill is not null,
        text = skill?.Text ?? string.Empty,
        version = skill?.Version ?? string.Empty,
        maxChars = ProjectSkill.MaxChars,
        template = ProjectSkill.Template,
        file = ProjectSkill.FilePath(scope.Project.RepositoryFolder, scope.DataFolder),
    };
}
