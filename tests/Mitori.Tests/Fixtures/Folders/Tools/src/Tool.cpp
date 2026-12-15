#include "Tool.h"
#include "../../Engine/include/math/Vec.h"
int RunTool() { Vec v{}; return ToolVersion() + static_cast<int>(v.x); }
