from .registry import REGISTRY, node, manifest, catalog, reflect_polars, import_function, load_user_imports
from .graph import Graph, run

# populate REGISTRY with the whole polars surface on import
reflect_polars()

# groups (composite nodes) -- importing registers the io.group_* boundary placeholders
from .composite import LIBRARY, group_info, load_user_nodes, register_groups, save_group  # noqa: E402

__all__ = ["REGISTRY", "node", "manifest", "catalog", "reflect_polars", "import_function",
           "load_user_imports", "Graph", "run", "group_info", "load_user_nodes", "save_group", "LIBRARY",
           "register_groups"]
