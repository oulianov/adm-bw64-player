// Port of libear src/common/convex_hull.cpp.
namespace AdmBw64Player.Ear;

static class ConvexHull {
    /// <summary>
    /// The facets of the convex hull of some points, each a rising list of the indices of its corners.
    /// A brute-force search that is only good for a few dozen points, none of them in line with two others.
    /// </summary>
    public static int[][] Facets(Vec3[] positions, double tolerance = 1e-5) {
        // The mean of the points is inside the hull
        Vec3 inside = default;
        foreach (Vec3 position in positions) {
            inside += position;
        }
        inside /= positions.Length;

        // A triangle is on the hull when all points are on the same side of its plane as the inside point
        List<(int A, int B, int C)> triangles = [];
        List<Vec3> triangleNormals = [];
        for (int i = 0; i < positions.Length; i++) {
            for (int j = i + 1; j < positions.Length; j++) {
                for (int k = j + 1; k < positions.Length; k++) {
                    Vec3 normal = Vec3.Cross(positions[j] - positions[i], positions[k] - positions[i]);
                    if (Vec3.Dot(normal, normal) <= tolerance) {
                        throw new ArgumentException("Loudspeaker positions must not be in line with each other.");
                    }
                    normal = normal.Normalized;

                    double dotInside = Vec3.Dot(normal, inside - positions[i]);
                    if (Math.Abs(dotInside) < tolerance) {
                        continue;
                    }

                    bool allOnInside = true;
                    foreach (Vec3 position in positions) {
                        double dotPoint = Vec3.Dot(normal, position - positions[i]);
                        if (!(dotInside > 0 ? dotPoint > -tolerance : dotPoint < tolerance)) {
                            allOnInside = false;
                            break;
                        }
                    }
                    if (allOnInside) {
                        triangles.Add((i, j, k));
                        triangleNormals.Add(normal);
                    }
                }
            }
        }

        // Triangles on the same plane are parts of the same facet
        List<SortedSet<int>> facets = [];
        List<Vec3> facetNormals = [];
        for (int t = 0; t < triangles.Count; t++) {
            (int a, int b, int c) = triangles[t];
            Vec3 normal = triangleNormals[t];
            SortedSet<int>? facet = null;
            for (int f = 0; f < facets.Count; f++) {
                Vec3 across = Vec3.Cross(facetNormals[f], normal);
                if (Math.Abs(Vec3.Dot(positions[a] - positions[facets[f].Min], facetNormals[f])) < tolerance &&
                    Vec3.Dot(across, across) < tolerance) {
                    facet = facets[f];
                    break;
                }
            }
            if (facet == null) {
                facets.Add(facet = []);
                facetNormals.Add(normal);
            }
            facet.Add(a);
            facet.Add(b);
            facet.Add(c);
        }
        return [.. facets.Select(facet => facet.ToArray())];
    }
}
