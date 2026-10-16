namespace OLab.Api.Dto;

public class ScriptsDto : ScopedObjectDto
{
  public ScriptsDto()
  {
    ObjectType = "script";
  }

  public string Source { get; set; } = string.Empty;
}