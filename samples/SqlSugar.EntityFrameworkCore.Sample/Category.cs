namespace SqlSugar.EntityFrameworkCore.Sample;

/// <summary>示例实体：分类树（自引用，对齐宿主的 BaseTreeEntity：删父时子节点 ParentId 由应用置空）。</summary>
public class Category : EntityBase
{
    /// <summary>编号（同租户内唯一）。</summary>
    public string Number { get; set; } = string.Empty;

    /// <summary>名称。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>父节点外键（根节点为 null）。</summary>
    public Guid? ParentId { get; set; }

    /// <summary>父节点导航。</summary>
    public Category? Parent { get; set; }

    /// <summary>子节点集合。</summary>
    public List<Category> Children { get; set; } = [];
}
