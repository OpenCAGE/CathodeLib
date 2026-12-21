using CATHODE;
using CATHODE.Enums;
using CATHODE.Scripting;
using CATHODE.Scripting.Internal;
using CATHODE.ShaderTypes;
using CathodeLib.Alphalight;
using CathodeLib.NavMesh;
using CathodeLib.ObjectExtensions;
using CathodeLib.Radiosity;
using CathodeLib.Sound;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using static CATHODE.Lights;
using static CATHODE.MaterialMappings.MaterialMapping;
using static CATHODE.MorphTargets.MorphTarget;
using static CATHODE.Movers.MOVER_DESCRIPTOR;
using static CATHODE.Movers.MOVER_DESCRIPTOR.GPU_CONSTANTS;
using static CATHODE.Movers.MOVER_DESCRIPTOR.RENDER_CONSTANTS;
using static CATHODE.Resources;

#if !(UNITY_EDITOR || UNITY_STANDALONE_WIN || GODOT)
namespace CathodeLib
{
    public class InstancedEntity : IComparable<InstancedEntity>
    {
        public class Parameters<T> : IComparable<Parameters<T>>
        {
            /// <summary>
            /// Values set on the entity itself at initialisation time. READ ONLY from outside this
            /// class: until something writes through one of the methods below, this is the entity
            /// template's own dictionary, shared with every other instance of the same entity.
            /// Giving each instance its own copy up front costs ~500MB on a level the size of Solace.
            /// </summary>
            public Dictionary<ShortGuid, T> Values;

            /// <summary>
            /// Any links to other entities that set parameter values. READ ONLY from outside this
            /// class, for the same reason as <see cref="Values"/> - it starts out as a shared empty.
            /// </summary>
            public Dictionary<ShortGuid, List<Tuple<ShortGuid, InstancedEntity>>> Links;

            private static readonly Dictionary<ShortGuid, T> NoValues = new Dictionary<ShortGuid, T>();
            private static readonly Dictionary<ShortGuid, List<Tuple<ShortGuid, InstancedEntity>>> NoLinks = new Dictionary<ShortGuid, List<Tuple<ShortGuid, InstancedEntity>>>();

            //True while Values is still someone else's dictionary.
            private bool _valuesShared = false;

            //Take a private copy of Values before writing to it.
            private void OwnValues()
            {
                if (!_valuesShared) return;
                Values = Values.Count == 0 ? new Dictionary<ShortGuid, T>() : new Dictionary<ShortGuid, T>(Values);
                _valuesShared = false;
            }

            //Same for Links, which starts life as the shared empty.
            private void OwnLinks()
            {
                if (!ReferenceEquals(Links, NoLinks)) return;
                Links = new Dictionary<ShortGuid, List<Tuple<ShortGuid, InstancedEntity>>>();
            }

            /// <summary>Set a value on this instance, taking a private copy of the template first.</summary>
            public void Set(ShortGuid guid, T value)
            {
                OwnValues();
                Values[guid] = value;
            }

            //The entity these belong to, so a resolution can be seeded on whoever asked for it.
            public InstancedEntity Owner;

            public Parameters(int capacity = 0)
            {
                Values = new Dictionary<ShortGuid, T>(capacity);
                Links = new Dictionary<ShortGuid, List<Tuple<ShortGuid, InstancedEntity>>>(capacity);
            }

            /// <summary>
            /// Start from an entity template's already-resolved values. The dictionary is copied,
            /// not shared - an instance goes on to have zones, aliases and parent variables written
            /// into it, and those are per-instance.
            /// </summary>
            public Parameters(Dictionary<ShortGuid, T> seed)
            {
                Values = seed ?? NoValues;
                Links = NoLinks;
                _valuesShared = true;
            }

            /// <summary>
            /// Start from a dictionary this instance owns outright - for the one type (transforms)
            /// whose values are mutable objects and so cannot be shared with the template.
            /// </summary>
            public Parameters(Dictionary<ShortGuid, T> owned, bool takeOwnership)
            {
                Values = owned ?? new Dictionary<ShortGuid, T>();
                Links = NoLinks;
                _valuesShared = !takeOwnership;
            }

            public bool Has(ShortGuid guid)
            {
                return Values.ContainsKey(guid);
            }

            /// <summary>
            /// Whether this instance has a value for the parameter from ANY source - its own, or a link
            /// driving it. <see cref="Has"/> only sees the former, so it answers "did the template set
            /// this", not "does this instance have one".
            /// </summary>
            public bool HasAny(ShortGuid guid)
            {
                return Values.ContainsKey(guid) || (Links.TryGetValue(guid, out var links) && links.Count != 0);
            }

            public T Get(ShortGuid guid)
            {
                //Check links first, these override the values.
                //When several links drive one parameter the LAST one wins, in the order the
                //connections are authored - links push their value in, so the final write is what
                //the parameter ends up holding.
                if (Links.TryGetValue(guid, out List<Tuple<ShortGuid, InstancedEntity>> links))
                    if (links.Count != 0)
                    {
                        //Note who asked, so a randomiser several entities down the chain can be
                        //seeded on them - see _resolutionRoot.
                        bool outermost = _resolutionRoot == null;
                        if (outermost) _resolutionRoot = Owner;
                        try { return links[links.Count - 1].Item2.GetAs<T>(links[links.Count - 1].Item1); }
                        finally { if (outermost) _resolutionRoot = null; }
                    }

                //Fall back to our own value
                if (Values.TryGetValue(guid, out T val))
                    return val;

                if (guid == ShortGuids.mapping)
                {
                    //This is a bodge for 'mapping' parameters, their type is actual FileType, but we handle them as cResource
                    //As such, their default value won't be populated, so return one here if it hasn't been set directly or via link
#if DEBUG
                    if (typeof(T) != typeof(cResource))
                        throw new Exception("Unexpected!");
#endif
                    return (T)(object)new cResource();
                }

                //Fall back to type defaults
                if (typeof(T) == typeof(cResource))
                    return (T)(object)new cResource();
                return default(T);
            }

            public List<InstancedEntity> GetLinks(ShortGuid guid)
            {
                List<InstancedEntity> entities = new List<InstancedEntity>();
                if (Links.TryGetValue(guid, out List<Tuple<ShortGuid, InstancedEntity>> ents))
                {
                    for (int i = 0; i < ents.Count; i++)
                    {
                        entities.Add(ents[i].Item2);
                    }
                }
                return entities;
            }

            public void AddLinks(ShortGuid guid, List<Tuple<ShortGuid, InstancedEntity>> links)
            {
                OwnLinks();
                if (Links.ContainsKey(guid))
                    Links[guid].AddRange(links);
                else
                    Links.Add(guid, links);
            }

            //For VariableEntities -> we want to override the default values and add links for matching variable names on the entity that instanced the composite they're contained in
            public void PopulateVariableParentInfo(Parameters<T> compInstParams, ShortGuid varGuid)
            {
                if (compInstParams.Values.TryGetValue(varGuid, out T value))
                {
                    OwnValues();
                    Values[varGuid] = value;
                }
                if (compInstParams.Links.TryGetValue(varGuid, out List<Tuple<ShortGuid, InstancedEntity>> parentLinks))
                {
                    OwnLinks();
                    if (!Links.TryGetValue(varGuid, out List<Tuple<ShortGuid, InstancedEntity>> existingLinks))
                    {
                        existingLinks = new List<Tuple<ShortGuid, InstancedEntity>>(parentLinks.Count);
                        Links[varGuid] = existingLinks;
                    }
                    existingLinks.AddRange(parentLinks); 
                }
            }

            //Any entity can have an Alias override the values on it, kinda similar to the above 
            public void PopulateAliasInfo(Parameters<T> aliasParams)
            {
                if (aliasParams.Values.Count != 0)
                    OwnValues();
                foreach (KeyValuePair<ShortGuid, T> value in aliasParams.Values)
                {
                    Values[value.Key] = value.Value;
                }
                foreach (KeyValuePair<ShortGuid, List<Tuple<ShortGuid, InstancedEntity>>> value in aliasParams.Links)
                {
                    AddLinks(value.Key, value.Value);
                }
            }

            #region Equality Checks
            public override bool Equals(object obj)
            {
                if (obj is Parameters<T> other)
                {
                    if (Values.Count != other.Values.Count) return false;
                    foreach (var kvp in Values)
                    {
                        if (!other.Values.TryGetValue(kvp.Key, out T otherValue) || !Equals(kvp.Value, otherValue))
                            return false;
                    }

                    if (Links.Count != other.Links.Count) return false;
                    foreach (var kvp in Links)
                    {
                        if (!other.Links.TryGetValue(kvp.Key, out List<Tuple<ShortGuid, InstancedEntity>> otherLinks))
                            return false;
                        if (kvp.Value.Count != otherLinks.Count) return false;
                        for (int i = 0; i < kvp.Value.Count; i++)
                        {
                            if (kvp.Value[i].Item1 != otherLinks[i].Item1 ||
                                kvp.Value[i].Item2 != otherLinks[i].Item2)
                                return false;
                        }
                    }

                    return true;
                }
                return false;
            }

            public override int GetHashCode()
            {
                int hashCode = -1757656154;
                foreach (var kvp in Values)
                {
                    hashCode = hashCode * -1521134295 + kvp.Key.GetHashCode();
                    hashCode = hashCode * -1521134295 + (kvp.Value?.GetHashCode() ?? 0);
                }
                foreach (var kvp in Links)
                {
                    hashCode = hashCode * -1521134295 + kvp.Key.GetHashCode();
                    hashCode = hashCode * -1521134295 + kvp.Value.Count.GetHashCode();
                    foreach (var link in kvp.Value)
                    {
                        hashCode = hashCode * -1521134295 + link.Item1.GetHashCode();
                        hashCode = hashCode * -1521134295 + (link.Item2?.GetHashCode() ?? 0);
                    }
                }
                return hashCode;
            }

            public static bool operator ==(Parameters<T> x, Parameters<T> y)
            {
                if (ReferenceEquals(x, null)) return ReferenceEquals(y, null);
                if (ReferenceEquals(y, null)) return false;
                return x.Equals(y);
            }

            public static bool operator !=(Parameters<T> x, Parameters<T> y)
            {
                return !(x == y);
            }

            public int CompareTo(Parameters<T> other)
            {
                if (other == null) return 1;
                if (ReferenceEquals(this, other)) return 0;

                int valuesCompare = CompareDictionaries(Values, other.Values);
                if (valuesCompare != 0) return valuesCompare;
                return CompareLinksDictionaries(Links, other.Links);
            }

            private int CompareDictionaries(Dictionary<ShortGuid, T> dict1, Dictionary<ShortGuid, T> dict2)
            {
                int countCompare = dict1.Count.CompareTo(dict2.Count);
                if (countCompare != 0) return countCompare;

                var keys1 = new List<ShortGuid>(dict1.Keys);
                var keys2 = new List<ShortGuid>(dict2.Keys);
                keys1.Sort();
                keys2.Sort();
                for (int i = 0; i < keys1.Count; i++)
                {
                    int keyCompare = keys1[i].CompareTo(keys2[i]);
                    if (keyCompare != 0) return keyCompare;

                    T val1 = dict1[keys1[i]];
                    T val2 = dict2[keys2[i]];
                    int valCompare = CompareValues(val1, val2);
                    if (valCompare != 0) return valCompare;
                }
                return 0;
            }

            private int CompareLinksDictionaries(Dictionary<ShortGuid, List<Tuple<ShortGuid, InstancedEntity>>> dict1, Dictionary<ShortGuid, List<Tuple<ShortGuid, InstancedEntity>>> dict2)
            {
                int countCompare = dict1.Count.CompareTo(dict2.Count);
                if (countCompare != 0) return countCompare;

                var keys1 = new List<ShortGuid>(dict1.Keys);
                var keys2 = new List<ShortGuid>(dict2.Keys);
                keys1.Sort();
                keys2.Sort();

                for (int i = 0; i < keys1.Count; i++)
                {
                    int keyCompare = keys1[i].CompareTo(keys2[i]);
                    if (keyCompare != 0) return keyCompare;

                    var list1 = dict1[keys1[i]];
                    var list2 = dict2[keys2[i]];
                    int listCountCompare = list1.Count.CompareTo(list2.Count);
                    if (listCountCompare != 0) return listCountCompare;

                    for (int j = 0; j < list1.Count; j++)
                    {
                        int item1Compare = list1[j].Item1.CompareTo(list2[j].Item1);
                        if (item1Compare != 0) return item1Compare;

                        int item2Compare = list1[j].Item2?.CompareTo(list2[j].Item2) ?? (list2[j].Item2 == null ? 0 : -1);
                        if (item2Compare != 0) return item2Compare;
                    }
                }

                return 0;
            }

            private int CompareValues(T val1, T val2)
            {
                if (val1 == null && val2 == null) return 0;
                if (val1 == null) return -1;
                if (val2 == null) return 1;

                if (val1 is IComparable<T> comparable1)
                {
                    return comparable1.CompareTo(val2);
                }
                if (val1 is IComparable comparable2)
                {
                    return comparable2.CompareTo(val2);
                }
                if (Equals(val1, val2)) return 0;
                return val1.GetHashCode().CompareTo(val2.GetHashCode());
            }
            #endregion
        }

        public class Transform : IComparable<Transform>
        {
            public Vector3 Position = new Vector3();
            public Vector3 Rotation = new Vector3();

            public Matrix4x4 AsMatrix()
            {
                Quaternion rotation = Quaternion.CreateFromYawPitchRoll(
                    Rotation.Y * (float)Math.PI / 180.0f,
                    Rotation.X * (float)Math.PI / 180.0f,
                    Rotation.Z * (float)Math.PI / 180.0f
                );

                return Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(Position);
            }

            public override string ToString()
            {
                return Position.ToString() + ", " + Rotation.ToString();
            }

            public static Transform operator *(Transform lhs, Transform rhs)
            {
                Matrix4x4 lhsMatrix = lhs.AsMatrix();
                Matrix4x4 rhsMatrix = rhs.AsMatrix();

                Matrix4x4 resultMatrix = lhsMatrix * rhsMatrix;
                Matrix4x4.Decompose(resultMatrix, out Vector3 scale, out Quaternion rotation, out Vector3 position);

                (decimal yaw, decimal pitch, decimal roll) = rotation.ToYawPitchRoll();

                return new Transform()
                {
                    Position = position,
                    Rotation = new Vector3((float)pitch, (float)yaw, (float)roll)
                };
            }

            #region Equality Checks
            public override bool Equals(object obj)
            {
                if (obj is Transform other)
                {
                    return this.Position.X == other.Position.X &&
                           this.Position.Y == other.Position.Y &&
                           this.Position.Z == other.Position.Z &&
                           this.Rotation.X == other.Rotation.X &&
                           this.Rotation.Y == other.Rotation.Y &&
                           this.Rotation.Z == other.Rotation.Z;
                }
                return false;
            }

            public override int GetHashCode()
            {
                int hashCode = -1757656154;
                hashCode = hashCode * -1521134295 + Position.X.GetHashCode();
                hashCode = hashCode * -1521134295 + Position.Y.GetHashCode();
                hashCode = hashCode * -1521134295 + Position.Z.GetHashCode();
                hashCode = hashCode * -1521134295 + Rotation.X.GetHashCode();
                hashCode = hashCode * -1521134295 + Rotation.Y.GetHashCode();
                hashCode = hashCode * -1521134295 + Rotation.Z.GetHashCode();
                return hashCode;
            }

            public static bool operator ==(Transform x, Transform y)
            {
                if (ReferenceEquals(x, null)) return ReferenceEquals(y, null);
                if (ReferenceEquals(y, null)) return false;
                return x.Position.X == y.Position.X &&
                       x.Position.Y == y.Position.Y &&
                       x.Position.Z == y.Position.Z &&
                       x.Rotation.X == y.Rotation.X &&
                       x.Rotation.Y == y.Rotation.Y &&
                       x.Rotation.Z == y.Rotation.Z;
            }

            public static bool operator !=(Transform x, Transform y)
            {
                return !(x == y);
            }

            public int CompareTo(Transform other)
            {
                if (other == null) return 1;
                if (ReferenceEquals(this, other)) return 0;

                int posCompare = CompareVector3(Position, other.Position);
                if (posCompare != 0) return posCompare;
                return CompareVector3(Rotation, other.Rotation);
            }

            private int CompareVector3(Vector3 a, Vector3 b)
            {
                int xCompare = a.X.CompareTo(b.X);
                if (xCompare != 0) return xCompare;

                int yCompare = a.Y.CompareTo(b.Y);
                if (yCompare != 0) return yCompare;

                return a.Z.CompareTo(b.Z);
            }
            #endregion
        }

        //Assigned by the constructor, seeded from this entity's EntityTemplate.
        public Parameters<bool> Bools;
        public Parameters<int> Integers;
        public Parameters<float> Floats;
        public Parameters<int> EnumIndexes;
        public Parameters<Vector3> Vectors;
        public Parameters<Transform> Transforms;
        public Parameters<cResource> Resources;
        public Parameters<string> Strings;

        public Level Level = null;
        public Entity Entity = null;
        public EntityPath Path = null;
        public Composite Composite = null;

        public EntityHandle Handle
        {
            get
            {
                //todo should store this really
                return new EntityHandle()
                {
                    composite_instance_id = ThisCompositeInstance.InstanceID,
                    entity_id = Entity.shortGUID
                };
            }
        }

        //This is information we generate at compile time - the Mover should contain everything, but we might be 
        //creating instanced info BEFORE the Mover is created, so there are separate members here to store that.
        public Movers.MOVER_DESCRIPTOR Mover = null;
        public Textures.TEX4 EnvironmentMap = null;
        public ShortGuid PrimaryZone = ShortGuid.Invalid;
        public ShortGuid SecondaryZone = ShortGuid.Invalid;
        public ShortGuid PrimaryZoneSourceInstance = ShortGuid.Invalid;
        public bool PrimaryZoneWasDirect = false;
        public ShortGuid PrimaryZoneDescentRoot = ShortGuid.Invalid;
        public int LightingMaster = 0; //seems to be deprecated - remove?

        //The composite and entity one step back in the path, responsible for creating this instance: will be null if at root
        public InstancedEntity ParentCompositeInstanceEntity = null;
        public InstancedComposite ParentCompositeInstance = null;

        //The current composite instance
        public InstancedComposite ThisCompositeInstance = null;

        //The composite instanced by this entity, one step forward in the path: will be null if this doesn't instance one
        public InstancedComposite ChildCompositeInstance = null;

        //Everything about this entity's parameters that cannot differ between two instances of it,
        //worked out once and shared - see EntityTemplate.
        private EntityTemplate _template = null;
        private bool _linksPopulated = false;

        /// <summary>
        /// The per-(entity, composite) half of an instanced entity: which parameters it has, the
        /// value each one starts at, and which of them something is linked to. None of that can come
        /// out differently for two instances of the same entity in the same composite, so it is done
        /// once here and an instance only copies the answers - Solace creates 556,288 InstancedEntity
        /// objects from far fewer distinct entities.
        /// </summary>
        public class EntityTemplate
        {
            //Filtered (pins and methods dropped) and deduped, in the order values were resolved in.
            public (ShortGuid, ParameterVariant, DataType)[] Parameters = new (ShortGuid, ParameterVariant, DataType)[0];

            //Only the parameters something is linked to, with each link's target already resolved to
            //the entity GUID PopulateLinks looks up. Empty for most entities.
            public LinkedParameter[] LinkedParameters = new LinkedParameter[0];

            //Null rather than empty when the entity has nothing of that type - most entities carry
            //parameters of two or three types, and an unused type should not cost a dictionary.
            public Dictionary<ShortGuid, bool> Bools;
            public Dictionary<ShortGuid, int> Integers;
            public Dictionary<ShortGuid, float> Floats;
            public Dictionary<ShortGuid, int> EnumIndexes;
            public Dictionary<ShortGuid, Vector3> Vectors;
            public Dictionary<ShortGuid, Transform> Transforms;
            public Dictionary<ShortGuid, cResource> Resources;
            public Dictionary<ShortGuid, string> Strings;

            public struct LinkedParameter
            {
                public ShortGuid Guid;
                public DataType Type;
                public (ShortGuid LinkedParamID, ShortGuid ConnectedEntity)[] Links;
            }
        }

        public InstancedEntity(Level level, Composite composite, Entity entity, EntityPath path, ConcurrentDictionary<(Entity, Composite), EntityTemplate> parameterCache, ConcurrentDictionary<(Composite, ShortGuid), Entity> entityLookupCache)
        {
            Level = level;
            Entity = entity;
            Path = path;
            Composite = composite;

            _template = parameterCache != null
                ? (parameterCache.TryGetValue((entity, composite), out EntityTemplate cached) ? cached : GetOrBuildTemplate(parameterCache, level, entity, composite))
                : BuildTemplate(level, entity, composite);

            Bools = new Parameters<bool>(_template.Bools);
            Integers = new Parameters<int>(_template.Integers);
            Floats = new Parameters<float>(_template.Floats);
            EnumIndexes = new Parameters<int>(_template.EnumIndexes);
            Vectors = new Parameters<Vector3>(_template.Vectors);
            Resources = new Parameters<cResource>(_template.Resources);
            Strings = new Parameters<string>(_template.Strings);

            //Transforms are the one type an instance cannot share with the template: the value is a
            //mutable object rather than a struct or a string, and callers hold on to it.
            Dictionary<ShortGuid, Transform> transforms = null;
            if (_template.Transforms != null)
            {
                transforms = new Dictionary<ShortGuid, Transform>(_template.Transforms.Count);
                foreach (KeyValuePair<ShortGuid, Transform> transform in _template.Transforms)
                    transforms.Add(transform.Key, new Transform() { Position = transform.Value.Position, Rotation = transform.Value.Rotation });
            }
            Transforms = new Parameters<Transform>(transforms, true);

            Bools.Owner = this; Integers.Owner = this; Floats.Owner = this; EnumIndexes.Owner = this;
            Vectors.Owner = this; Transforms.Owner = this; Resources.Owner = this; Strings.Owner = this;

            //TODO: need to handle triggersequences a bit different i think? they can apply parameter data down
        }

        //Out of the constructor, so the lambda's closure is allocated on a cache miss rather than on every construction
        private static EntityTemplate GetOrBuildTemplate(ConcurrentDictionary<(Entity, Composite), EntityTemplate> parameterCache, Level level, Entity entity, Composite composite)
        {
            return parameterCache.GetOrAdd((entity, composite), key => BuildTemplate(level, key.Item1, key.Item2));
        }

        private static EntityTemplate BuildTemplate(Level level, Entity entity, Composite composite)
        {
            EntityTemplate template = new EntityTemplate();

            //Get all parameters that supply values
            List<(ShortGuid, ParameterVariant, DataType)> parameters = level.Commands.Utils.GetAllParameters(entity, composite);
            if (parameters == null)
                parameters = new List<(ShortGuid, ParameterVariant, DataType)>();

            parameters.RemoveAll(o =>
                o.Item2 == ParameterVariant.REFERENCE_PIN ||
                o.Item2 == ParameterVariant.TARGET_PIN ||
                o.Item2 == ParameterVariant.METHOD_FUNCTION ||
                o.Item2 == ParameterVariant.METHOD_PIN
            );

            //NOTE: GetAllParameters does not check for duplicates, so do that now - need to fix that.
            // An example of another issue is {UI_ReactionGame} - the child UI_Attached should not add another 'success' entry - parent should override it
            HashSet<(ShortGuid, ParameterVariant, DataType)> seen = new HashSet<(ShortGuid, ParameterVariant, DataType)>();
            List<(ShortGuid, ParameterVariant, DataType)> selected = new List<(ShortGuid, ParameterVariant, DataType)>(parameters.Count);

            switch (entity.variant)
            {
                //For aliases, only factor in the parameters and links that are actually set, since these are OVERRIDES
                case EntityVariant.ALIAS:
                    {
                        Dictionary<ShortGuid, (ShortGuid, ParameterVariant, DataType)> paramLookup = new Dictionary<ShortGuid, (ShortGuid, ParameterVariant, DataType)>(parameters.Count);
                        foreach (var param in parameters)
                        {
                            if (!paramLookup.ContainsKey(param.Item1))
                                paramLookup[param.Item1] = param;
                        }

                        foreach (Parameter p in entity.parameters)
                        {
                            if (p.content == null)
                                continue;
                            if (paramLookup.TryGetValue(p.name, out var param) && seen.Add(param))
                                selected.Add(param);
                        }
                        //TODO: also need to factor in parent links somehow (?) -> actually, i think we can disregard logic links?
                        foreach (EntityConnector c in entity.childLinks)
                        {
                            if (paramLookup.TryGetValue(c.thisParamID, out var param) && seen.Add(param))
                                selected.Add(param);
                        }
                    }
                    break;
                //For others, get all default values, as well as ones that are set
                default:
                    foreach (var entry in parameters)
                        if (seen.Add(entry))
                            selected.Add(entry);
                    break;
            }

            template.Parameters = selected.ToArray();

            //Get the values off the entity, or create the default value if its not set
            foreach ((ShortGuid guid, ParameterVariant variant, DataType datatype) in template.Parameters)
            {
                switch (datatype)
                {
                    //should really make this a utility
                    case DataType.BOOL:
                        {
                            bool value = false;
                            Parameter p = entity.GetParameter(guid);
                            switch (p?.content?.dataType)
                            {
                                case DataType.INTEGER:
                                    value = ((cInteger)p.content).value == 1;
                                    break;
                                case DataType.FLOAT:
                                    value = ((cFloat)p.content).value == 1.0f;
                                    break;
                                case DataType.BOOL:
                                    value = ((cBool)p.content).value;
                                    break;
                                case DataType.FILEPATH:
                                case DataType.STRING:
                                case DataType.ENUM_STRING:
                                    value = ((cString)p.content).value.ToUpper() == "TRUE";
                                    break;
                                default:
                                    value = ((cBool)level.Commands.Utils.CreateDefaultParameterData(entity, composite, guid)).value;
                                    break;
                            }
                            if (template.Bools == null) template.Bools = new Dictionary<ShortGuid, bool>();
                            template.Bools.Add(guid, value);
                        }
                        break;
                    case DataType.INTEGER:
                        {
                            int value = 0;
                            Parameter p = entity.GetParameter(guid);
                            switch (p?.content?.dataType)
                            {
                                case DataType.ENUM:
                                    value = ((cEnum)p.content).enumIndex;
                                    break;
                                case DataType.INTEGER:
                                    value = ((cInteger)p.content).value;
                                    break;
                                case DataType.FLOAT:
                                    value = (int)((cFloat)p.content).value;
                                    break;
                                case DataType.BOOL:
                                    value = ((cBool)p.content).value ? 1 : 0;
                                    break;
                                case DataType.FILEPATH:
                                case DataType.STRING:
                                case DataType.ENUM_STRING:
                                    try
                                    {
                                        value = Convert.ToInt32(((cString)p.content).value);
                                    }
                                    catch { }
                                    break;
                                default:
                                    value = ((cInteger)level.Commands.Utils.CreateDefaultParameterData(entity, composite, guid)).value;
                                    break;
                            }
                            if (template.Integers == null) template.Integers = new Dictionary<ShortGuid, int>();
                            template.Integers.Add(guid, value);
                        }
                        break;
                    case DataType.FLOAT:
                        {
                            float value = 0.0f;
                            Parameter p = entity.GetParameter(guid);
                            switch (p?.content?.dataType)
                            {
                                case DataType.ENUM:
                                    value = ((cEnum)p.content).enumIndex;
                                    break;
                                case DataType.INTEGER:
                                    value = ((cInteger)p.content).value;
                                    break;
                                case DataType.FLOAT:
                                    value = ((cFloat)p.content).value;
                                    break;
                                case DataType.BOOL:
                                    value = ((cBool)p.content).value ? 1 : 0;
                                    break;
                                case DataType.FILEPATH:
                                case DataType.STRING:
                                case DataType.ENUM_STRING:
                                    try
                                    {
                                        //note - we hit this a lot as seemingly reference is often a string but flagged in our logic a float
                                        value = Convert.ToSingle(((cString)p.content).value);
                                    }
                                    catch { }
                                    break;
                                default:
                                    value = ((cFloat)level.Commands.Utils.CreateDefaultParameterData(entity, composite, guid)).value;
                                    break;
                            }
                            if (template.Floats == null) template.Floats = new Dictionary<ShortGuid, float>();
                            if (!template.Floats.ContainsKey(guid)) //todo - deprecate this when the hashset above is fixed
                                template.Floats.Add(guid, value);
                        }
                        break;
                    case DataType.ENUM:
                        {
                            int value = 0;
                            Parameter p = entity.GetParameter(guid);
                            switch (p?.content?.dataType)
                            {
                                case DataType.ENUM:
                                    value = ((cEnum)p.content).enumIndex;
                                    break;
                                case DataType.INTEGER:
                                    value = ((cInteger)p.content).value;
                                    break;
                                case DataType.FLOAT:
                                    value = (int)((cFloat)p.content).value;
                                    break;
                                case DataType.BOOL:
                                    value = ((cBool)p.content).value ? 1 : 0;
                                    break;
                                case DataType.FILEPATH:
                                case DataType.STRING:
                                case DataType.ENUM_STRING:
                                    try
                                    {
                                        value = Convert.ToInt32(((cString)p.content).value); //todo - if this is ever string, it's probably actually the enum as a string. need to check if that's even supported.
                                    }
                                    catch { }
                                    break;
                                default:
                                    value = ((cEnum)level.Commands.Utils.CreateDefaultParameterData(entity, composite, guid)).enumIndex;
                                    break;
                            }
                            if (template.EnumIndexes == null) template.EnumIndexes = new Dictionary<ShortGuid, int>();
                            template.EnumIndexes.Add(guid, value);
                        }
                        break;
                    case DataType.VECTOR:
                        {
                            Vector3 value = new Vector3();
                            Parameter p = entity.GetParameter(guid);
                            switch (p?.content?.dataType)
                            {
                                case DataType.VECTOR:
                                    value = ((cVector3)p.content).value;
                                    break;
                                case DataType.TRANSFORM:
                                    value = ((cTransform)p.content).position;
                                    break;
                                default:
                                    value = ((cVector3)level.Commands.Utils.CreateDefaultParameterData(entity, composite, guid)).value;
                                    break;
                            }
                            if (template.Vectors == null) template.Vectors = new Dictionary<ShortGuid, Vector3>();
                            template.Vectors.Add(guid, value);
                        }
                        break;
                    case DataType.TRANSFORM:
                        {
                            Transform value = new Transform();
                            Parameter p = entity.GetParameter(guid);
                            switch (p?.content?.dataType)
                            {
                                case DataType.VECTOR:
                                    value = new Transform() { Position = ((cVector3)p.content).value };
                                    break;
                                case DataType.TRANSFORM:
                                    cTransform t = (cTransform)p.content;
                                    value = new Transform() { Position = t.position, Rotation = t.rotation };
                                    break;
                                default:
                                    cTransform tD = (cTransform)level.Commands.Utils.CreateDefaultParameterData(entity, composite, guid);
                                    value = new Transform() { Position = tD.position, Rotation = tD.rotation };
                                    break;
                            }

                            if (template.Transforms == null) template.Transforms = new Dictionary<ShortGuid, Transform>();
                            template.Transforms.Add(guid, value);
                        }
                        break;
                    case DataType.RESOURCE:
                        {
                            //A default is only made when the entity carries none: making one mints and reserves a random id
                            Parameter p = entity.GetParameter(guid);
                            cResource value = p?.content?.dataType == DataType.RESOURCE ? (cResource)p.content : new cResource();
                            if (template.Resources == null) template.Resources = new Dictionary<ShortGuid, cResource>();
                            template.Resources.Add(guid, value);
                        }
                        break;
                    case DataType.FILEPATH:
                        {
                            Parameter p = entity.GetParameter(guid);
                            //I have bodged material remappings in as a guid that points to the remapping, rather than storing it as a filepath.
                            //However since it's actually down as a filepath internally, I need to add a special case to convert it back here (and down below).
                            if (guid == ShortGuids.mapping && p?.content?.dataType == DataType.RESOURCE)
                            {
                                //The test above already makes it a resource: no default (and no random id) to throw away
                                cResource value = (cResource)p.content;
                                if (template.Resources == null) template.Resources = new Dictionary<ShortGuid, cResource>();
                                template.Resources.Add(guid, value);
                            }
                            else
                            {
                                string value = "";
                                switch (p?.content?.dataType)
                                {
                                    case DataType.FILEPATH:
                                    case DataType.STRING:
                                    case DataType.ENUM_STRING:
                                        value = ((cString)p.content).value;
                                        break;
                                    default:
                                        cString sD = (cString)level.Commands.Utils.CreateDefaultParameterData(entity, composite, guid);
                                        value = sD?.value ?? "";
                                        break;
                                }
                                if (template.Strings == null) template.Strings = new Dictionary<ShortGuid, string>();
                                template.Strings.Add(guid, value);
                            }
                        }
                        break;
                    case DataType.ENUM_STRING:
                    case DataType.STRING:
                        {
                            string value = "";
                            Parameter p = entity.GetParameter(guid);
                            switch (p?.content?.dataType)
                            {
                                case DataType.FILEPATH:
                                case DataType.STRING:
                                case DataType.ENUM_STRING:
                                    value = ((cString)p.content).value;
                                    break;
                                case DataType.ENUM:
                                    value = level.Commands.Utils.GetEnum(((cEnum)p.content).enumID).Entries.FirstOrDefault(o => o.Index == ((cEnum)p.content).enumIndex).ToString(); //todo is this right?
                                    break;
                                case DataType.INTEGER:
                                    value = ((cInteger)p.content).value.ToString();
                                    break;
                                case DataType.FLOAT:
                                    value = ((cFloat)p.content).value.ToString();
                                    break;
                                case DataType.BOOL:
                                    value = ((cBool)p.content).value ? "TRUE" : "FALSE";
                                    break;
                                default:
                                    cString sD = (cString)level.Commands.Utils.CreateDefaultParameterData(entity, composite, guid);
                                    value = sD.value;
                                    break;
                            }

                            if (template.Strings == null) template.Strings = new Dictionary<ShortGuid, string>();
                            template.Strings.Add(guid, value);
                        }
                        break;
                }
            }

            //Which parameters something is linked to, and where each link points. Resolving the
            //target entity here rather than once per instance drops a scan of childLinks per
            //parameter and a composite lookup per link, on every one of the level's instances.
            List<EntityTemplate.LinkedParameter> linked = new List<EntityTemplate.LinkedParameter>();
            foreach ((ShortGuid guid, ParameterVariant variant, DataType datatype) in template.Parameters)
            {
                List<(ShortGuid, ShortGuid)> targets = null;
                for (int i = 0; i < entity.childLinks.Count; i++)
                {
                    EntityConnector connector = entity.childLinks[i];
                    if (connector.thisParamID != guid)
                        continue;
                    Entity connectedEnt = composite.GetEntityByID(connector.linkedEntityID);
                    if (connectedEnt == null)
                        continue;
                    if (targets == null) targets = new List<(ShortGuid, ShortGuid)>();
                    targets.Add((connector.linkedParamID, connectedEnt.shortGUID));
                }
                if (targets == null)
                    continue;
                linked.Add(new EntityTemplate.LinkedParameter() { Guid = guid, Type = datatype, Links = targets.ToArray() });
            }
            if (linked.Count != 0)
                template.LinkedParameters = linked.ToArray();

            return template;
        }


        public void PopulateLinks(List<InstancedEntity> entities)
        {
            PopulateLinks(entities, null);
        }

        public void PopulateLinks(List<InstancedEntity> entities, Dictionary<ShortGuid, InstancedEntity> entityByGuid)
        {
            if (entityByGuid == null)
            {
                entityByGuid = new Dictionary<ShortGuid, InstancedEntity>(entities.Count);
                foreach (var ent in entities)
                {
                    entityByGuid[ent.Entity.shortGUID] = ent;
                }
            }

            if (!_linksPopulated)
            {
                _linksPopulated = true;
                foreach (EntityTemplate.LinkedParameter linked in _template.LinkedParameters)
                {
                    ShortGuid guid = linked.Guid;
                    DataType datatype = linked.Type;

                    List<Tuple<ShortGuid, InstancedEntity>> linksParsed = new List<Tuple<ShortGuid, InstancedEntity>>(linked.Links.Length);
                    for (int i = 0; i < linked.Links.Length; i++)
                    {
                        if (entityByGuid.TryGetValue(linked.Links[i].ConnectedEntity, out InstancedEntity instancedEntity))
                        {
                            linksParsed.Add(new Tuple<ShortGuid, InstancedEntity>(linked.Links[i].LinkedParamID, instancedEntity));
                        }
                    }

                    if (linksParsed.Count == 0)
                        continue;

                    switch (datatype)
                    {
                        case DataType.BOOL:
                            Bools.AddLinks(guid, linksParsed);
                            break;
                        case DataType.INTEGER:
                            Integers.AddLinks(guid, linksParsed);
                            break;
                        case DataType.FLOAT:
                            Floats.AddLinks(guid, linksParsed);
                            break;
                        case DataType.ENUM:
                            EnumIndexes.AddLinks(guid, linksParsed);
                            break;
                        case DataType.VECTOR:
                            Vectors.AddLinks(guid, linksParsed);
                            break;
                        case DataType.TRANSFORM:
                            Transforms.AddLinks(guid, linksParsed);
                            break;
                        case DataType.RESOURCE:
                            Resources.AddLinks(guid, linksParsed);
                            break;
                        case DataType.FILEPATH:
                            if (guid == ShortGuids.mapping) //pt2 of the material mapping change
                                Resources.AddLinks(guid, linksParsed);
                            else
                                Strings.AddLinks(guid, linksParsed);
                            break;
                        case DataType.ENUM_STRING:
                        case DataType.STRING:
                            Strings.AddLinks(guid, linksParsed);
                            break;
                    }
                }
            }

            //If this entity is a Composite interface type, we need to look for the parent entity that instanced our composite and forward the links on.
            if (Entity.variant == EntityVariant.VARIABLE)
            {
                if (ParentCompositeInstanceEntity != null)
                {
                    VariableEntity var = (VariableEntity)Entity;
                    ShortGuid varGuid = var.name;

                    Bools.PopulateVariableParentInfo(ParentCompositeInstanceEntity.Bools, varGuid);
                    Integers.PopulateVariableParentInfo(ParentCompositeInstanceEntity.Integers, varGuid);
                    Floats.PopulateVariableParentInfo(ParentCompositeInstanceEntity.Floats, varGuid);
                    EnumIndexes.PopulateVariableParentInfo(ParentCompositeInstanceEntity.EnumIndexes, varGuid);
                    Vectors.PopulateVariableParentInfo(ParentCompositeInstanceEntity.Vectors, varGuid);
                    Transforms.PopulateVariableParentInfo(ParentCompositeInstanceEntity.Transforms, varGuid);
                    Resources.PopulateVariableParentInfo(ParentCompositeInstanceEntity.Resources, varGuid);
                    Strings.PopulateVariableParentInfo(ParentCompositeInstanceEntity.Strings, varGuid);
                }
            }
        }

        public void ApplyAlias(InstancedAlias alias)
        {
            Bools.PopulateAliasInfo(alias.InstancedInfo.Bools);
            Integers.PopulateAliasInfo(alias.InstancedInfo.Integers);
            Floats.PopulateAliasInfo(alias.InstancedInfo.Floats);
            EnumIndexes.PopulateAliasInfo(alias.InstancedInfo.EnumIndexes);
            Vectors.PopulateAliasInfo(alias.InstancedInfo.Vectors);
            Transforms.PopulateAliasInfo(alias.InstancedInfo.Transforms);
            Resources.PopulateAliasInfo(alias.InstancedInfo.Resources);
            Strings.PopulateAliasInfo(alias.InstancedInfo.Strings);
        }

        public T GetAs<T>(string name = "reference")
        {
            ShortGuid guid = name == "reference" ? ShortGuids.reference : ShortGuidUtils.Generate(name);
            return GetAs<T>(guid);
        }

        public T GetAs<T>(ShortGuid guid)
        {
            switch (Entity.variant)
            {
                case EntityVariant.FUNCTION:
                    {
                        FunctionEntity func = (FunctionEntity)Entity;
                        if (func.function.IsFunctionType)
                        {
                            return GetFunctionData<T>(guid, func.function.AsFunctionType);
                        }
                        else
                        {
                            if (guid != ShortGuids.reference && ChildCompositeInstance != null)
                            {
                                InstancedEntity pinEntity = FindChildVariablePin(guid);
                                if (pinEntity != null)
                                    return pinEntity.GetAs<T>();
                            }
                            return GetFunctionData<T>(guid, FunctionType.CompositeInterface);
                        }
                    }

                case EntityVariant.VARIABLE:
                    {
                        VariableEntity var = (VariableEntity)Entity;
                        switch (var.type)
                        {
                            case DataType.BOOL:
                                bool b = Bools.Get(var.name);
                                if (typeof(T) == typeof(int))
                                    return (T)(object)(b ? 1 : 0);
                                if (typeof(T) == typeof(float))
                                    return (T)(object)(float)(b ? 1.0f : 0.0f);
                                if (typeof(T) == typeof(bool))
                                    return (T)(object)b;
                                if (typeof(T) == typeof(string))
                                    return (T)(object)(string)(b ? "TRUE" : "FALSE");
                                break;
                            case DataType.INTEGER:
                                int i = Integers.Get(var.name);
                                if (typeof(T) == typeof(int))
                                    return (T)(object)i;
                                if (typeof(T) == typeof(float))
                                    return (T)(object)(float)i;
                                if (typeof(T) == typeof(bool))
                                    return (T)(object)(i == 1);
                                if (typeof(T) == typeof(string))
                                    return (T)(object)i.ToString();
                                break;
                            case DataType.FLOAT:
                                float f = Floats.Get(var.name);
                                if (typeof(T) == typeof(int))
                                    return (T)(object)(int)f;
                                if (typeof(T) == typeof(float))
                                    return (T)(object)f;
                                if (typeof(T) == typeof(bool))
                                    return (T)(object)(f == 1.0f);
                                if (typeof(T) == typeof(string))
                                    return (T)(object)f.ToString();
                                break;
                            case DataType.ENUM:
                                int e = EnumIndexes.Get(var.name);
                                if (typeof(T) == typeof(int))
                                    return (T)(object)e;
                                if (typeof(T) == typeof(float))
                                    return (T)(object)(float)e;
                                if (typeof(T) == typeof(bool))
                                    return (T)(object)(e == 1);
                                break;
                            case DataType.VECTOR:
                                Vector3 v = Vectors.Get(var.name);
                                if (typeof(T) == typeof(Vector3))
                                    return (T)(object)v;
                                if (typeof(T) == typeof(Transform))
                                    return (T)(object)new Transform() { Position = v };
                                break;
                            case DataType.TRANSFORM:
                                Transform t = Transforms.Get(var.name);
                                if (typeof(T) == typeof(Vector3))
                                    return (T)(object)t.Position;
                                if (typeof(T) == typeof(Transform))
                                    return (T)(object)t;
                                break;
                            case DataType.RESOURCE:
                                cResource r = Resources.Get(var.name);
                                if (typeof(T) == typeof(cResource))
                                    return (T)(object)r;
                                break;
                            case DataType.STRING:
                                string s = Strings.Get(var.name);
                                if (typeof(T) == typeof(int) && int.TryParse(s, out int sI))
                                    return (T)(object)(int)sI;
                                if (typeof(T) == typeof(float) && float.TryParse(s, out float sF))
                                    return (T)(object)(float)sF;
                                if (typeof(T) == typeof(bool))
                                    return (T)(object)(bool)(s.ToUpper() == "TRUE");
                                if (typeof(T) == typeof(string))
                                    return (T)(object)s;
                                break;
                            case DataType.NONE:
                            case DataType.OBJECT:
                                {
                                    if (TryResolveOwnChildLink<T>(var.name, out T linkedValue))
                                        return linkedValue;
                                }
                                break;
                        }
                    }
                    break;

                case EntityVariant.ALIAS:
                    if (typeof(T) == typeof(bool) && Bools.Has(guid))
                        return (T)(object)Bools.Get(guid);
                    if (typeof(T) == typeof(int) && Integers.Has(guid))
                        return (T)(object)Integers.Get(guid);
                    if (typeof(T) == typeof(float) && Floats.Has(guid))
                        return (T)(object)Floats.Get(guid);
                    if (typeof(T) == typeof(Vector3) && Vectors.Has(guid))
                        return (T)(object)Vectors.Get(guid);
                    if (typeof(T) == typeof(Transform) && Transforms.Has(guid))
                        return (T)(object)Transforms.Get(guid);
                    if (typeof(T) == typeof(cResource) && Resources.Has(guid))
                        return (T)(object)Resources.Get(guid);
                    if (typeof(T) == typeof(string) && Strings.Has(guid))
                        return (T)(object)Strings.Get(guid);
                    try
                    {
                        if (typeof(T) == typeof(bool)) return (T)(object)Bools.Get(guid);
                        if (typeof(T) == typeof(int)) return (T)(object)Integers.Get(guid);
                        if (typeof(T) == typeof(float)) return (T)(object)Floats.Get(guid);
                        if (typeof(T) == typeof(Vector3)) return (T)(object)Vectors.Get(guid);
                        if (typeof(T) == typeof(Transform)) return (T)(object)Transforms.Get(guid);
                        if (typeof(T) == typeof(cResource)) return (T)(object)Resources.Get(guid);
                        if (typeof(T) == typeof(string)) return (T)(object)Strings.Get(guid);
                    }
                    catch { /* fall through to defaults */ }
                    break;

                case EntityVariant.PROXY:
                    //resolve the proxy and forward (?)
                    break;
            }

            //todo - really we shouldn't get here after handling proxies (i think?). should throw.
            if (typeof(T) == typeof(bool))
                return (T)(object)false;
            else if (typeof(T) == typeof(int))
                return (T)(object)0;
            else if (typeof(T) == typeof(float))
                return (T)(object)0.0f;
            else if (typeof(T) == typeof(Vector3))
                return (T)(object)new Vector3(0, 0, 0);
            else if (typeof(T) == typeof(Transform))
            {
                if (Transforms.Has(ShortGuids.position))
                    return (T)(object)Transforms.Get(ShortGuids.position);
                else
                    return (T)(object)new Transform();
            }
            else if (typeof(T) == typeof(cResource))
                return (T)(object)new cResource();
            else
            {
                throw new Exception("Unhandled");
            }
        }

        private T GetFunctionData<T>(ShortGuid guid, FunctionType type)
        {
            if (guid != ShortGuids.reference)
            {
                //Get the value of the parameter, taking in to account anything applied by to the instance
                //Try to get from the most appropriate collection first, then convert if needed
                if (Bools.Has(guid))
                {
                    bool value = Bools.Get(guid);
                    return GetValueAs<T>(value);
                }
                else if (Integers.Has(guid))
                {
                    int value = Integers.Get(guid);
                    return GetValueAs<T>(value);
                }
                else if (EnumIndexes.Has(guid))
                {
                    int value = EnumIndexes.Get(guid);
                    return GetValueAs<T>(value);
                }
                else if (Floats.Has(guid))
                {
                    float value = Floats.Get(guid);
                    return GetValueAs<T>(value);
                }
                else if (Vectors.Has(guid))
                {
                    Vector3 value = Vectors.Get(guid);
                    return GetValueAs<T>(value);
                }
                else if (Transforms.Has(guid))
                {
                    Transform value = Transforms.Get(guid);
                    return GetValueAs<T>(value);
                }
                else if (Resources.Has(guid))
                {
                    cResource value = Resources.Get(guid);
                    return GetValueAs<T>(value);
                }
                else if (Strings.Has(guid))
                {
                    string value = Strings.Get(guid);
                    return GetValueAs<T>(value);
                }
            }
            else
            {
                //Calculate the reference value based on the entity's internal logic
                switch (type)
                {
                    case FunctionType.Character:
                        {
                            Transform result = CalculateWorldTransform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.Checkpoint:
                        {
                            string result = "";
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.CoverExclusionArea:
                        {
                            Transform result = CalculateWorldTransform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.DeleteBlankPanel:
                        {
                            DOOR_MECHANISM door_mechanism = (DOOR_MECHANISM)EnumIndexes.Get(ShortGuids.door_mechanism);
                            bool result = door_mechanism != DOOR_MECHANISM.BLANK;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.DeleteButtonDisk:
                        {
                            BUTTON_TYPE button_type = (BUTTON_TYPE)EnumIndexes.Get(ShortGuids.button_type);
                            bool result = true;
                            if (button_type == BUTTON_TYPE.DISK)
                            {
                                DOOR_MECHANISM door_mechanism = (DOOR_MECHANISM)EnumIndexes.Get(ShortGuids.door_mechanism);
                                result = door_mechanism != DOOR_MECHANISM.HIDDEN_BUTTON && door_mechanism != DOOR_MECHANISM.BUTTON;
                            }
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.DeleteButtonKeys:
                        {
                            BUTTON_TYPE button_type = (BUTTON_TYPE)EnumIndexes.Get(ShortGuids.button_type);
                            bool result = true;
                            if (button_type == BUTTON_TYPE.KEYS)
                            {
                                DOOR_MECHANISM door_mechanism = (DOOR_MECHANISM)EnumIndexes.Get(ShortGuids.door_mechanism);
                                result = door_mechanism != DOOR_MECHANISM.HIDDEN_BUTTON && door_mechanism != DOOR_MECHANISM.BUTTON;
                            }
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.DeleteCuttingPanel:
                        {
                            DOOR_MECHANISM door_mechanism = (DOOR_MECHANISM)EnumIndexes.Get(ShortGuids.door_mechanism);
                            bool result = door_mechanism != DOOR_MECHANISM.HIDDEN_BUTTON &&
                                         door_mechanism != DOOR_MECHANISM.HIDDEN_KEYPAD &&
                                         door_mechanism != DOOR_MECHANISM.HIDDEN_HACKING &&
                                         door_mechanism != DOOR_MECHANISM.HIDDEN_LEVER;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.DeleteHacking:
                        {
                            DOOR_MECHANISM door_mechanism = (DOOR_MECHANISM)EnumIndexes.Get(ShortGuids.door_mechanism);
                            bool result = door_mechanism != DOOR_MECHANISM.HACKING && door_mechanism != DOOR_MECHANISM.HIDDEN_HACKING;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.DeleteHousing:
                        {
                            if (!Bools.Get(ShortGuids.is_door))
                            {
                                bool result = true;
                                return GetValueAs<T>(result);
                            }
                            {
                                DOOR_MECHANISM door_mechanism = (DOOR_MECHANISM)EnumIndexes.Get(ShortGuids.door_mechanism);
                                bool result = door_mechanism != DOOR_MECHANISM.HIDDEN_BUTTON &&
                                             door_mechanism != DOOR_MECHANISM.HIDDEN_KEYPAD &&
                                             door_mechanism != DOOR_MECHANISM.HIDDEN_HACKING &&
                                             door_mechanism != DOOR_MECHANISM.HIDDEN_LEVER &&
                                             door_mechanism != DOOR_MECHANISM.BUTTON &&
                                             door_mechanism != DOOR_MECHANISM.KEYPAD &&
                                             door_mechanism != DOOR_MECHANISM.HACKING &&
                                             door_mechanism != DOOR_MECHANISM.LEVER;
                                return GetValueAs<T>(result);
                            }
                        }
                    case FunctionType.DeleteKeypad:
                        {
                            DOOR_MECHANISM door_mechanism = (DOOR_MECHANISM)EnumIndexes.Get(ShortGuids.door_mechanism);
                            bool result = door_mechanism != DOOR_MECHANISM.KEYPAD && door_mechanism != DOOR_MECHANISM.HIDDEN_KEYPAD;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.DeletePullLever:
                        {
                            LEVER_TYPE lever_type = (LEVER_TYPE)EnumIndexes.Get(ShortGuids.lever_type);
                            bool result = true;
                            if (lever_type == LEVER_TYPE.PULL)
                            {
                                DOOR_MECHANISM door_mechanism = (DOOR_MECHANISM)EnumIndexes.Get(ShortGuids.door_mechanism);
                                result = door_mechanism != DOOR_MECHANISM.HIDDEN_LEVER && door_mechanism != DOOR_MECHANISM.LEVER;
                            }
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.DeleteRotateLever:
                        {
                            LEVER_TYPE lever_type = (LEVER_TYPE)EnumIndexes.Get(ShortGuids.lever_type);
                            bool result = true;
                            if (lever_type == LEVER_TYPE.ROTATE)
                            {
                                DOOR_MECHANISM door_mechanism = (DOOR_MECHANISM)EnumIndexes.Get(ShortGuids.door_mechanism);
                                result = door_mechanism != DOOR_MECHANISM.HIDDEN_LEVER && door_mechanism != DOOR_MECHANISM.LEVER;
                            }
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.DoorStatus:
                        {
                            int result = 0;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FilterAnd:
                        {
                            List<InstancedEntity> filters = Bools.GetLinks(ShortGuids.filter);
                            bool result = true;
                            for (int i = 0; i < filters.Count; i++)
                            {
                                if (!filters[i].GetAs<bool>())
                                {
                                    result = false;
                                    break;
                                }
                            }
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FilterNot:
                        {
                            List<InstancedEntity> filters = Bools.GetLinks(ShortGuids.filter);
                            bool result = filters.Count == 0 ? true : !filters[0].GetAs<bool>();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FilterOr:
                        {
                            List<InstancedEntity> filters = Bools.GetLinks(ShortGuids.filter);
                            bool result = false;
                            for (int i = 0; i < filters.Count; i++)
                            {
                                if (filters[i].GetAs<bool>())
                                {
                                    result = true;
                                    break;
                                }
                            }
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatAbsolute:
                        {
                            float result = Math.Abs(Floats.Get(ShortGuids.Input));
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatAdd:
                        {
                            float result = Floats.Get(ShortGuids.LHS) + Floats.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatAdd_All:
                        {
                            List<InstancedEntity> numbers = Floats.GetLinks(ShortGuids.Numbers);
                            float sum = 0;
                            for (int i = 0; i < numbers.Count; i++)
                                sum += numbers[i].GetAs<float>();
                            return GetValueAs<T>(sum);
                        }
                    case FunctionType.FloatClamp:
                        {
                            float val = Floats.Get(ShortGuids.Value);
                            float min = Floats.Get(ShortGuids.Min);
                            float max = Floats.Get(ShortGuids.Max);
                            if (val < min) val = min;
                            if (val > max) val = max;
                            return GetValueAs<T>(val);
                        }
                    case FunctionType.FloatClampMultiply:
                        {
                            float val = Floats.Get(ShortGuids.LHS);
                            float min = Floats.Get(ShortGuids.Min);
                            float max = Floats.Get(ShortGuids.Max) * Floats.Get(ShortGuids.RHS);
                            if (val < min) val = min;
                            if (val > max) val = max;
                            return GetValueAs<T>(val);
                        }
                    case FunctionType.FloatDivide:
                        {
                            float rhs = Floats.Get(ShortGuids.RHS);
                            float result = Math.Abs(rhs) < 0.0001f ? 0.0f : (Floats.Get(ShortGuids.LHS) / rhs);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatEquals:
                        {
                            bool result = Math.Abs(Floats.Get(ShortGuids.LHS) - Floats.Get(ShortGuids.RHS)) < Math.Abs(Floats.Get(ShortGuids.Threshold));
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatGetLinearProportion:
                        {
                            float min = Floats.Get(ShortGuids.Min);
                            float max = Floats.Get(ShortGuids.Max);
                            float mid = Floats.Get(ShortGuids.Input);
                            float result = (mid - min) / (max - min);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatGreaterThan:
                        {
                            float lhs = Floats.Get(ShortGuids.LHS);
                            float rhs = Floats.Get(ShortGuids.RHS);
                            float threshold = Floats.Get(ShortGuids.Threshold);
                            bool result = Math.Abs(lhs - rhs) >= threshold && lhs > rhs;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatGreaterThanOrEqual:
                        {
                            float lhs = Floats.Get(ShortGuids.LHS);
                            float rhs = Floats.Get(ShortGuids.RHS);
                            float threshold = Floats.Get(ShortGuids.Threshold);
                            bool result = Math.Abs(lhs - rhs) < threshold || lhs > rhs;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatLessThan:
                        {
                            float lhs = Floats.Get(ShortGuids.LHS);
                            float rhs = Floats.Get(ShortGuids.RHS);
                            float threshold = Floats.Get(ShortGuids.Threshold);
                            bool result = Math.Abs(lhs - rhs) >= threshold && lhs < rhs;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatLessThanOrEqual:
                        {
                            float lhs = Floats.Get(ShortGuids.LHS);
                            float rhs = Floats.Get(ShortGuids.RHS);
                            float threshold = Floats.Get(ShortGuids.Threshold);
                            bool result = Math.Abs(lhs - rhs) < threshold || lhs < rhs;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatLinearInterpolateSpeed:
                    case FunctionType.FloatLinearInterpolateTimed:
                        {
                            float result = Floats.Get(ShortGuids.Initial_Value);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatLinearProportion:
                        {
                            float min = Floats.Get(ShortGuids.Initial_Value);
                            float max = Floats.Get(ShortGuids.Target_Value);
                            float result = min + (max - min) * Floats.Get(ShortGuids.Proportion);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatMax:
                        {
                            float lhs = Floats.Get(ShortGuids.LHS);
                            float rhs = Floats.Get(ShortGuids.RHS);
                            float result = lhs > rhs ? lhs : rhs;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatMax_All:
                        {
                            List<InstancedEntity> numbers = Floats.GetLinks(ShortGuids.Numbers);
                            float max = 0;
                            for (int i = 0; i < numbers.Count; i++)
                            {
                                float number = numbers[i].GetAs<float>();
                                if (max < number) max = number;
                            }
                            return GetValueAs<T>(max);
                        }
                    case FunctionType.FloatMin:
                        {
                            float lhs = Floats.Get(ShortGuids.LHS);
                            float rhs = Floats.Get(ShortGuids.RHS);
                            float result = lhs < rhs ? lhs : rhs;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatMin_All:
                        {
                            List<InstancedEntity> numbers = Floats.GetLinks(ShortGuids.Numbers);
                            float min = 0;
                            if (numbers.Count > 0)
                            {
                                min = numbers[0].GetAs<float>();
                                for (int i = 1; i < numbers.Count; i++)
                                {
                                    float number = numbers[i].GetAs<float>();
                                    if (number < min) min = number;
                                }
                            }
                            return GetValueAs<T>(min);
                        }
                    case FunctionType.FloatModulate:
                        {
                            float PI = 3.1415926535897932333797165867879296635503123989707390137482903185973555f;

                            float offset = Floats.Get(ShortGuids.bias);
                            float amplitude = Floats.Get(ShortGuids.amplitude);

                            float phase = Floats.Get(ShortGuids.phase) / 360.0f;
                            float output = phase % 1.0f;

                            WAVE_SHAPE wave_shape = (WAVE_SHAPE)EnumIndexes.Get(ShortGuids.wave_shape);
                            switch (wave_shape)
                            {
                                case WAVE_SHAPE.SIN:
                                    output = (float)Math.Sin(output * 2.0f * PI);
                                    break;
                                case WAVE_SHAPE.SAW:
                                    output = (0.5f - output) * 2.0f;
                                    break;
                                case WAVE_SHAPE.REV_SAW:
                                    output = (output - 0.5f) * 2.0f;
                                    break;
                                case WAVE_SHAPE.SQUARE:
                                    output = (output < 0.5f) ? 1.0f : -1.0f;
                                    break;
                                case WAVE_SHAPE.TRIANGLE:
                                    if (output < 0.25f) output = output * 4.0f;
                                    else if (output < 0.75f) output = (0.5f - output) * 4.0f;
                                    else output = (output - 1.0f) * 4.0f;
                                    break;
                            }
                            float result = offset + amplitude * output;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatModulateRandom:
                        {
                            float result = Bools.Get(ShortGuids.start_on_reset) ? 1.0f : 0.0f;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatMultiply:
                        {
                            float result = Floats.Get(ShortGuids.LHS) * Floats.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatMultiply_All:
                        {
                            List<InstancedEntity> numbers = Floats.GetLinks(ShortGuids.Numbers);
                            float sum = 0;
                            if (numbers.Count > 0)
                            {
                                sum = numbers[0].GetAs<float>();
                                for (int i = 1; i < numbers.Count; i++)
                                    sum *= numbers[i].GetAs<float>();
                            }
                            return GetValueAs<T>(sum);
                        }
                    case FunctionType.FloatMultiplyClamp:
                        {
                            float val = Floats.Get(ShortGuids.LHS) * Floats.Get(ShortGuids.RHS);
                            float min = Floats.Get(ShortGuids.Min);
                            float max = Floats.Get(ShortGuids.Max);
                            if (val < min) val = min;
                            if (val > max) val = max;
                            return GetValueAs<T>(val);
                        }
                    case FunctionType.FloatNotEqual:
                        {
                            bool result = !(Math.Abs(Floats.Get(ShortGuids.LHS) - Floats.Get(ShortGuids.RHS)) < Math.Abs(Floats.Get(ShortGuids.Threshold)));
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatReciprocal:
                        {
                            float result = 1.0f / Floats.Get(ShortGuids.Input);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatRemainder:
                        {
                            float result = Floats.Get(ShortGuids.LHS) % Floats.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatSqrt:
                        {
                            float result = (float)Math.Sqrt(Math.Abs(Floats.Get(ShortGuids.Input)));
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.FloatSubtract:
                        {
                            float result = Floats.Get(ShortGuids.LHS) - Floats.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.GetGatingToolLevel:
                        {
                            int result = 0;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.GetPlayerHasGatingTool:
                        {
                            bool result = false;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.GetPlayerHasKeycard:
                        {
                            bool result = false;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.GetRotation:
                        {
                            Vector3 result = Transforms.Get(ShortGuids.Input).Rotation;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.GetTranslation:
                        {
                            Vector3 result = Transforms.Get(ShortGuids.Input).Position;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.GetX:
                        {
                            float result = Vectors.Get(ShortGuids.Input).X;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.GetY:
                        {
                            float result = Vectors.Get(ShortGuids.Input).Y;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.GetZ:
                        {
                            float result = Vectors.Get(ShortGuids.Input).Z;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.HasAccessAtDifficulty:
                        {
                            bool result = false;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerAbsolute:
                        {
                            int result = Math.Abs(Integers.Get(ShortGuids.Input));
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerAdd:
                        {
                            int result = Integers.Get(ShortGuids.LHS) + Integers.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerAdd_All:
                        {
                            List<InstancedEntity> numbers = Integers.GetLinks(ShortGuids.Numbers);
                            int sum = 0;
                            for (int i = 0; i < numbers.Count; i++)
                                sum += numbers[i].GetAs<int>();
                            return GetValueAs<T>(sum);
                        }
                    case FunctionType.IntegerAnd:
                        {
                            int result = Integers.Get(ShortGuids.LHS) & Integers.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerCompliment:
                        {
                            int result = ~Integers.Get(ShortGuids.Input);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerDivide:
                        {
                            int result = Integers.Get(ShortGuids.LHS) / Integers.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerEquals:
                        {
                            bool result = Integers.Get(ShortGuids.LHS) == Integers.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerGreaterThan:
                        {
                            bool result = Integers.Get(ShortGuids.LHS) > Integers.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerGreaterThanOrEqual:
                        {
                            bool result = Integers.Get(ShortGuids.LHS) >= Integers.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerLessThan:
                        {
                            bool result = Integers.Get(ShortGuids.LHS) < Integers.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerLessThanOrEqual:
                        {
                            bool result = Integers.Get(ShortGuids.LHS) <= Integers.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerMax:
                        {
                            int lhs = Integers.Get(ShortGuids.LHS);
                            int rhs = Integers.Get(ShortGuids.RHS);
                            int result = lhs > rhs ? lhs : rhs;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerMax_All:
                        {
                            List<InstancedEntity> numbers = Integers.GetLinks(ShortGuids.Numbers);
                            int max = 0;
                            for (int i = 0; i < numbers.Count; i++)
                            {
                                int number = numbers[i].GetAs<int>();
                                if (max < number) max = number;
                            }
                            return GetValueAs<T>(max);
                        }
                    case FunctionType.IntegerMin:
                        {
                            int lhs = Integers.Get(ShortGuids.LHS);
                            int rhs = Integers.Get(ShortGuids.RHS);
                            int result = lhs < rhs ? lhs : rhs;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerMin_All:
                        {
                            List<InstancedEntity> numbers = Integers.GetLinks(ShortGuids.Numbers);
                            int min = 0;
                            if (numbers.Count > 0)
                            {
                                min = numbers[0].GetAs<int>();
                                for (int i = 1; i < numbers.Count; i++)
                                {
                                    int number = numbers[i].GetAs<int>();
                                    if (number < min) min = number;
                                }
                            }
                            return GetValueAs<T>(min);
                        }
                    case FunctionType.IntegerMultiply:
                        {
                            int result = Integers.Get(ShortGuids.LHS) * Integers.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerMultiply_All:
                        {
                            List<InstancedEntity> numbers = Integers.GetLinks(ShortGuids.Numbers);
                            int sum = 0;
                            if (numbers.Count > 0)
                            {
                                sum = numbers[0].GetAs<int>();
                                for (int i = 1; i < numbers.Count; i++)
                                    sum *= numbers[i].GetAs<int>();
                            }
                            return GetValueAs<T>(sum);
                        }
                    case FunctionType.IntegerNotEqual:
                        {
                            bool result = Integers.Get(ShortGuids.LHS) != Integers.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerOr:
                        {
                            int result = Integers.Get(ShortGuids.LHS) | Integers.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerRemainder:
                        {
                            int result = Integers.Get(ShortGuids.LHS) % Integers.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.IntegerSubtract:
                        {
                            int result = Integers.Get(ShortGuids.LHS) - Integers.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.JOB_SpottingPosition:
                        {
                            Transform result = CalculateWorldTransform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.LogicGate:
                        {
                            bool result = Bools.Get(ShortGuids.allow);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.LogicGateAnd:
                        {
                            bool result = Bools.Get(ShortGuids.LHS) && Bools.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.LogicGateEquals:
                        {
                            bool result = Bools.Get(ShortGuids.LHS) == Bools.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.LogicGateNotEqual:
                        {
                            bool result = Bools.Get(ShortGuids.LHS) != Bools.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.LogicGateOr:
                        {
                            bool result = Bools.Get(ShortGuids.LHS) || Bools.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.LogicNot:
                        {
                            bool result = !Bools.Get(ShortGuids.Input);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.LogicOnce:
                        {
                            bool result = true;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.LogicSwitch:
                        {
                            bool result = Bools.Get(ShortGuids.initial_value);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.NavMeshArea:
                        {
                            Transform result = CalculateWorldTransform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.NavMeshBarrier:
                        {
                            Transform result = CalculateWorldTransform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.NavMeshExclusionArea:
                        {
                            Transform result = CalculateWorldTransform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.NavMeshReachabilitySeedPoint:
                        {
                            Transform result = CalculateWorldTransform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.NavMeshWalkablePlatform:
                        {
                            Transform result = CalculateWorldTransform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.NonPersistentBool:
                        {
                            bool result = Bools.Get(ShortGuids.initial_value);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.NonPersistentInt:
                        {
                            int result = Integers.Get(ShortGuids.initial_value);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.PathfindingAlienBackstageNode:
                        {
                            Transform result = CalculateWorldTransform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.PathfindingManualNode:
                        {
                            Transform result = CalculateWorldTransform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.PathfindingTeleportNode:
                        {
                            Transform result = CalculateWorldTransform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.PathfindingWaitNode:
                        {
                            Transform result = CalculateWorldTransform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.PlatformConstantBool:
                        {
                            bool result = Bools.Get(ShortGuids.NextGen);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.PlatformConstantFloat:
                        {
                            float result = Floats.Get(ShortGuids.NextGen);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.PlatformConstantInt:
                        {
                            int result = Integers.Get(ShortGuids.NextGen);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.PositionDistance:
                        {
                            float result = 0.0f;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.RandomBool:
                        {
                            _unseededRolls++;
                            bool result = (float)new Random().NextDouble() < 0.5f;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.RandomFloat:
                        {
                            float min = Floats.Get(ShortGuids.Min);
                            float range = Floats.Get(ShortGuids.Max) - min;
                            float rand = (float)new Random(GetDeterministicSeed()).NextDouble() * range;
                            float result = rand + min;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.RandomInt:
                        {
                            int min = Integers.Get(ShortGuids.Min);
                            int range = Integers.Get(ShortGuids.Max) - min;
                            int rand = range > 0 ? new Random(GetDeterministicSeed()).Next(range) : 0;
                            int result = rand + min;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.RandomSelect:
                        {
                            if (TryResolveRandomSelectInput<T>(out T selected))
                                return selected;
                            break;
                        }
                    case FunctionType.RandomVector:
                        {
                            _unseededRolls++;
                            float minX = Integers.Get(ShortGuids.MinX);
                            float rangeX = Integers.Get(ShortGuids.MaxX) - minX;
                            float randX = (float)new Random().NextDouble() * rangeX;
                            float minY = Integers.Get(ShortGuids.MinY);
                            float rangeY = Integers.Get(ShortGuids.MaxY) - minY;
                            float randY = (float)new Random().NextDouble() * rangeY;
                            float minZ = Integers.Get(ShortGuids.MinZ);
                            float rangeZ = Integers.Get(ShortGuids.MaxZ) - minZ;
                            float randZ = (float)new Random().NextDouble() * rangeZ;

                            Vector3 result = new Vector3(randX + minX, randY + minY, randZ + minZ);
                            if (Bools.Get(ShortGuids.Normalised))
                            {
                                float length = (float)Math.Sqrt(result.X * result.X + result.Y * result.Y + result.Z * result.Z);
                                if (length == 0.0f)
                                    result = new Vector3(0, 1, 0);
                                result /= length;
                            }
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.RegisterCharacterModel:
                        if (typeof(T) == typeof(string))
                            return (T)(object)Strings.Get(ShortGuids.display_model);
                        break;
                    case FunctionType.SetBool:
                        {
                            bool result = Bools.Get(ShortGuids.Input);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.SetColour:
                        {
                            Vector3 result = Vectors.Get(ShortGuids.Colour);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.SetFloat:
                        {
                            float result = Floats.Get(ShortGuids.Input);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.SetInteger:
                        {
                            int result = Integers.Get(ShortGuids.Input);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.SetString:
                        if (typeof(T) == typeof(string))
                            return (T)(object)Strings.Get(ShortGuids.initial_value);
                        break;
                    case FunctionType.SetVector:
                        {
                            Vector3 result = new Vector3(Floats.Get(ShortGuids.x), Floats.Get(ShortGuids.y), Floats.Get(ShortGuids.z));
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.SetVector2:
                        {
                            Vector3 result = Vectors.Get(ShortGuids.Input);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.SoundObject:
                        {
                            Transform result = new Transform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.SpottingExclusionArea:
                        {
                            Transform result = CalculateWorldTransform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.TriggerCameraVolume:
                        {
                            float result = 0.0f;
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.TriggerSelect:
                        {
                            if (TryResolveTriggerSelectObject<T>(ShortGuids.index, out T selected))
                                return selected;
                            break;
                        }
                    case FunctionType.TriggerSelect_Direct:
                        {
                            if (TryResolveTriggerSelectObject<T>(ShortGuids.TriggeredIndex, out T selected))
                                return selected;
                            break;
                        }
                    case FunctionType.VariableBool:
                        {
                            bool result = Bools.Get(ShortGuids.initial_value);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.VariableColour:
                        {
                            Vector3 result = Vectors.Get(ShortGuids.initial_colour);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.VariableEnum:
                        {
                            int result = EnumIndexes.Get(ShortGuids.initial_value);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.VariableFlashScreenColour:
                        {
                            Vector3 result = Vectors.Get(ShortGuids.initial_colour);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.VariableFloat:
                        {
                            float result = Floats.Get(ShortGuids.initial_value);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.VariableInt:
                        {
                            int result = Integers.Get(ShortGuids.initial_value);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.VariablePosition:
                        {
                            Transform result = new Transform();
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.VariableString:
                        if (typeof(T) == typeof(string))
                            return (T)(object)Strings.Get(ShortGuids.initial_value);
                        break;
                    case FunctionType.VariableVector:
                        {
                            Vector3 result = new Vector3(Floats.Get(ShortGuids.initial_x), Floats.Get(ShortGuids.initial_y), Floats.Get(ShortGuids.initial_z));
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.VariableVector2:
                        {
                            Vector3 result = Vectors.Get(ShortGuids.initial_value);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.VectorLinearInterpolateTimed:
                        {
                            Vector3 result = Vectors.Get(ShortGuids.Initial_Value);
                            return GetValueAs<T>(result);
                        }
                    case FunctionType.VectorScale:
                        {
                            Vector3 result = Vectors.Get(ShortGuids.LHS) * Vectors.Get(ShortGuids.RHS);
                            return GetValueAs<T>(result);
                        }
                }
            }

            FunctionType? inherited = Level.Commands.Utils.GetInheritedFunction(type);
            if (inherited.HasValue)
            {
                //If the child class might supply a value, check it
                return GetFunctionData<T>(guid, inherited.Value);
            }
            else
            {
                //We've reached the bottom of the inheritance, so just return a default value
                if (typeof(T) == typeof(bool))
                    return (T)(object)false;
                else if (typeof(T) == typeof(int))
                    return (T)(object)0;
                else if (typeof(T) == typeof(float))
                    return (T)(object)0.0f;
                else if (typeof(T) == typeof(Vector3))
                    return (T)(object)new Vector3(0, 0, 0);
                else if (typeof(T) == typeof(Transform))
                {
                    if (Transforms.Has(ShortGuids.position))
                        return (T)(object)Transforms.Get(ShortGuids.position);
                    else
                        return (T)(object)new Transform();
                }
                else if (typeof(T) == typeof(cResource))
                    return (T)(object)new cResource();
                else if (typeof(T) == typeof(string))
                    return (T)(object)""; //NULL_STRING
                else
                {
                    throw new Exception("Unhandled");
                }
            }
        }

        private InstancedEntity FindChildVariablePin(ShortGuid pinName)
        {
            if (ChildCompositeInstance?.Entities == null)
                return null;
            for (int i = 0; i < ChildCompositeInstance.Entities.Count; i++)
            {
                InstancedEntity child = ChildCompositeInstance.Entities[i];
                if (child?.Entity is VariableEntity variable && variable.name == pinName)
                    return child;
            }
            return null;
        }

        private InstancedEntity FindEntityInThisComposite(ShortGuid entityId)
        {
            if (ThisCompositeInstance?.Entities == null)
                return null;
            for (int i = 0; i < ThisCompositeInstance.Entities.Count; i++)
            {
                InstancedEntity entity = ThisCompositeInstance.Entities[i];
                if (entity?.Entity != null && entity.Entity.shortGUID == entityId)
                    return entity;
            }
            return null;
        }

        private bool TryResolveOwnChildLink<T>(ShortGuid thisParamId, out T value)
        {
            value = default;
            if (Entity?.childLinks == null)
                return false;
            for (int i = 0; i < Entity.childLinks.Count; i++)
            {
                EntityConnector link = Entity.childLinks[i];
                if (link.thisParamID != thisParamId)
                    continue;
                InstancedEntity target = FindEntityInThisComposite(link.linkedEntityID);
                if (target == null)
                    continue;
                value = target.GetAs<T>(link.linkedParamID);
                return true;
            }
            return false;
        }

        private bool TryResolveObjectPinLink<T>(ShortGuid objectPin, out T value)
        {
            value = default;
            return TryResolveOwnChildLink(objectPin, out value);
        }

        private bool TryResolveTriggerSelectObject<T>(ShortGuid indexParameter, out T value)
        {
            value = default;
            int index = Integers.Get(indexParameter);
            if (index < 0)
                index = 0;
            if (index >= ShortGuids.TriggerSelectObjectPins.Length)
                index = ShortGuids.TriggerSelectObjectPins.Length - 1;
            return TryResolveObjectPinLink(ShortGuids.TriggerSelectObjectPins[index], out value);
        }

        private bool TryResolveRandomSelectInput<T>(out T value)
        {
            value = default;
            if (Entity?.childLinks == null)
                return false;

            List<EntityConnector> inputs = null;
            for (int i = 0; i < Entity.childLinks.Count; i++)
            {
                EntityConnector link = Entity.childLinks[i];
                if (link.thisParamID != ShortGuids.Input)
                    continue;
                if (inputs == null)
                    inputs = new List<EntityConnector>();
                inputs.Add(link);
            }
            if (inputs == null || inputs.Count == 0)
                return false;

            int seed = GetDeterministicSeed();
            //A type default is not an instruction: every RandomSelect in the game carries an authored
            //Seed of 0.5, and honouring it collapses a whole level to a single roll. Only a Seed the
            //entity actually carries, or one driven by a link, overrides the per-instance seed.
            if (Entity?.GetParameter(ShortGuids.Seed) != null ||
                (Floats.Links != null && Floats.Links.ContainsKey(ShortGuids.Seed)))
            {
                float seedFloat = Floats.Get(ShortGuids.Seed);
                if (seedFloat != 0.0f)
                    seed = seedFloat.GetHashCode();
            }

            int pick = new Random(seed).Next(inputs.Count);
            EntityConnector chosen = inputs[pick];
            InstancedEntity target = FindEntityInThisComposite(chosen.linkedEntityID);
            if (target == null)
                return false;
            value = target.GetAs<T>(chosen.linkedParamID);
            return true;
        }

        // The entity whose parameter is being resolved right now, for the length of that resolution.
        // A composite marked is_shared is instanced ONCE and every user links to that one instance, so
        // a randomiser inside it would hand all of them the same roll - seeding on the entity that
        // ASKED restores the variety. It has to be tracked rather than passed down because the chain
        // from a parameter to the randomiser runs through several entities and only the outermost
        // caller is the one to seed on. Thread-static because the instancing pass resolves in parallel.
        [ThreadStatic] private static InstancedEntity _resolutionRoot;

        //The murmur3 32-bit finaliser: spreads a clustered input across the whole range.
        private static int Avalanche(int value)
        {
            unchecked
            {
                uint h = (uint)value;
                h ^= h >> 16;
                h *= 0x85ebca6b;
                h ^= h >> 13;
                h *= 0xc2b2ae35;
                h ^= h >> 16;
                return (int)h;
            }
        }

        internal int GetDeterministicSeed()
        {
            unchecked
            {
                //Whoever asked, if anyone did; otherwise this entity, which is the same thing when
                //nothing is being resolved through a link.
                InstancedEntity subject = _resolutionRoot ?? this;
                int seed = subject.Entity != null ? (int)subject.Entity.shortGUID.AsUInt32 : 0;
                //The instance the subject itself lives in is what makes it unique - the parent entity's
                //own composite instance is shared by every sibling, so seeding on that alone hands a
                //roomful of screens the same roll. Both are mixed in: the parent adds nothing unique
                //but costs nothing, and keeps two entities of the same name under different parents apart.
                if (subject.ThisCompositeInstance != null)
                    seed = (seed * 397) ^ (int)subject.ThisCompositeInstance.InstanceID.AsUInt32;
                if (subject.ParentCompositeInstanceEntity?.ThisCompositeInstance != null)
                    seed = (seed * 397) ^ (int)subject.ParentCompositeInstanceEntity.ThisCompositeInstance.InstanceID.AsUInt32;
                //Mix the randomiser's own identity back in so two different randomisers reached by
                //the same caller do not roll in lockstep.
                if (!ReferenceEquals(subject, this) && Entity != null)
                    seed = (seed * 397) ^ (int)Entity.shortGUID.AsUInt32;
                //Avalanche it. Composite instance ids come out in clusters, and Random(seed).Next(n)
                //returns the same value for a whole run of nearby seeds.
                seed = Avalanche(seed);
                return seed == 0 ? 1 : seed;
            }
        }

        private T GetDefaultValueAs<T>()
        {
            if (typeof(T) == typeof(bool))
                return (T)(object)false;
            else if (typeof(T) == typeof(int))
                return (T)(object)0;
            else if (typeof(T) == typeof(float))
                return (T)(object)0.0f;
            else if (typeof(T) == typeof(Vector3))
                return (T)(object)new Vector3(0, 0, 0);
            else if (typeof(T) == typeof(Transform))
                return (T)(object)new Transform();
            else if (typeof(T) == typeof(cResource))
                return (T)(object)new cResource();
            else if (typeof(T) == typeof(string))
                return (T)(object)"";
            else
                return default(T);
        }

        private T GetValueAs<T>(object value)
        {
            if (value == null)
                return GetDefaultValueAs<T>();

            Type valueType = value.GetType();

            if (typeof(T) == valueType)
            {
                return (T)value;
            }
            else if (valueType == typeof(bool))
            {
                bool b = (bool)value;
                if (typeof(T) == typeof(int))
                    return (T)(object)(b ? 1 : 0);
                if (typeof(T) == typeof(float))
                    return (T)(object)(b ? 1.0f : 0.0f);
                if (typeof(T) == typeof(string))
                    return (T)(object)(b ? "TRUE" : "FALSE");
            }
            else if (valueType == typeof(int))
            {
                int i = (int)value;
                if (typeof(T) == typeof(bool))
                    return (T)(object)(i != 0);
                if (typeof(T) == typeof(float))
                    return (T)(object)(float)i;
                if (typeof(T) == typeof(string))
                    return (T)(object)i.ToString();
            }
            else if (valueType == typeof(float))
            {
                float f = (float)value;
                if (typeof(T) == typeof(bool))
                    return (T)(object)(f != 0.0f);
                if (typeof(T) == typeof(int))
                    return (T)(object)(int)f;
                if (typeof(T) == typeof(string))
                    return (T)(object)f.ToString();
                if (typeof(T) == typeof(Vector3))
                    return (T)(object)new Vector3(f, f, f);
                if (typeof(T) == typeof(Transform))
                    return (T)(object)new Transform() { Position = new Vector3(f, f, f) };
            }
            else if (valueType == typeof(string))
            {
                string s = (string)value;
                if (typeof(T) == typeof(bool))
                {
                    bool result = s.ToUpper() == "TRUE";
                    return (T)(object)result;
                }
                if (typeof(T) == typeof(int))
                {
                    if (int.TryParse(s, out int result))
                        return (T)(object)result;
                    return (T)(object)0;
                }
                if (typeof(T) == typeof(float))
                {
                    if (float.TryParse(s, out float result))
                        return (T)(object)result;
                    return (T)(object)0.0f;
                }
            }
            else if (valueType == typeof(Vector3))
            {
                Vector3 v = (Vector3)value;
                if (typeof(T) == typeof(Transform))
                    return (T)(object)new Transform() { Position = v };
            }
            else if (valueType == typeof(Transform))
            {
                Transform t = (Transform)value;
                if (typeof(T) == typeof(Vector3))
                    return (T)(object)t.Position;
            }

            if (!typeof(T).IsInstanceOfType(value))
                return GetDefaultValueAs<T>();

            return (T)value;
        }

        #region Equality Checks
        public override bool Equals(object obj)
        {
            if (obj is InstancedEntity other)
            {
                return this.Path == other.Path;
            }
            return false;
        }

        public override int GetHashCode()
        {
            return Path?.GetHashCode() ?? 0;
        }

        public static bool operator ==(InstancedEntity x, InstancedEntity y)
        {
            if (ReferenceEquals(x, null)) return ReferenceEquals(y, null);
            if (ReferenceEquals(y, null)) return false;
            return x.Path == y.Path;
        }

        public static bool operator !=(InstancedEntity x, InstancedEntity y)
        {
            return !(x == y);
        }

        public int CompareTo(InstancedEntity other)
        {
            if (other == null) return 1;
            if (ReferenceEquals(this, other)) return 0;

            uint thisPathValue = Path?.ToUInt32() ?? 0;
            uint otherPathValue = other.Path?.ToUInt32() ?? 0;
            if (thisPathValue > otherPathValue)
                return 1;
            else if (thisPathValue < otherPathValue)
                return -1;
            return 0;
        }

        public (Vector3 position, Quaternion rotation) CalculateWorldPositionRotation()
        {
            Matrix4x4 worldMatrix = CalculateWorldTransformMatrix();
            Matrix4x4.Decompose(worldMatrix, out Vector3 scale, out Quaternion rotation, out Vector3 position);
            return (position, rotation);
        }

        public Transform CalculateWorldTransform()
        {
            (Vector3 position, Quaternion rotation) = CalculateWorldPositionRotation();
            (decimal yaw, decimal pitch, decimal roll) = rotation.ToYawPitchRoll();
            return new Transform()
            {
                Position = position,
                Rotation = new Vector3((float)pitch, (float)yaw, (float)roll)
            };
        }

        public Matrix4x4 CalculateWorldTransformMatrix()
        {
            /* Once the pass has generated every instance (SettlePlacement), what places an entity - its
             * own transform, the links driving it, the composite instances above it - never changes, and
             * the walk and the bakers ask for the same chains again and again: every entity re-derives its
             * composite instance's matrix, and that instance's parent's, up to the root. So a settled
             * entity keeps its answer. Not while something is being resolved through a link, though: a
             * randomiser down a link is seeded on whoever asked (_resolutionRoot), so there the same entity
             * can rightly place differently, and that is worked out fresh as it always was - as is any
             * answer that rolled an unseeded randomiser, which differs on every ask. */
            bool keep = _placementSettled && _resolutionRoot == null;
            if (keep)
            {
                SettledMatrix settled = System.Threading.Volatile.Read(ref _worldMatrix);
                if (settled != null)
                    return settled.Value;
            }
            int rolls = _unseededRolls;

            Transform localTransform = GetAs<Transform>(ShortGuids.position);
            Matrix4x4 localMatrix = localTransform?.AsMatrix() ?? Matrix4x4.Identity;
            if (ParentCompositeInstanceEntity != null)
            {
                Matrix4x4 parentWorldMatrix = ParentCompositeInstanceEntity.CalculateWorldTransformMatrix();
                localMatrix = localMatrix * parentWorldMatrix;
            }

            if (keep && rolls == _unseededRolls)
                System.Threading.Volatile.Write(ref _worldMatrix, new SettledMatrix(localMatrix));
            return localMatrix;
        }

        //A settled entity's world matrix (see CalculateWorldTransformMatrix). Boxed so that publishing it is one reference write.
        private sealed class SettledMatrix
        {
            public readonly Matrix4x4 Value;
            public SettledMatrix(Matrix4x4 value) { Value = value; }
        }
        private SettledMatrix _worldMatrix;
        private bool _placementSettled = false;

        //Unseeded randomiser rolls on this thread - an answer that took one is never kept.
        [ThreadStatic] private static int _unseededRolls;

        /// <summary>
        /// Called by the instancing pass once every instance is generated: this entity's transform, links and parent chain are
        /// final, so its world matrix can be kept from here.
        /// </summary>
        internal void SettlePlacement()
        {
            _placementSettled = true;
        }
        #endregion
    }

    public class InstancedAlias
    {
        public List<ShortGuid> ActivePath = new List<ShortGuid>();
        public InstancedEntity InstancedInfo;
    }

    public class InstancedComposite : IComparable<InstancedComposite>
    {
        public ShortGuid InstanceID;
        public Composite Composite;
        public List<InstancedEntity> Entities = new List<InstancedEntity>();

        /// <summary>The instanced entity in the parent composite that opened this instance - null for the root and required assets.</summary>
        public InstancedEntity Opener;

        #region Equality Checks
        public override bool Equals(object obj)
        {
            if (obj is InstancedComposite other)
            {
                return this.InstanceID == other.InstanceID;
            }
            return false;
        }

        public override int GetHashCode()
        {
            return InstanceID.GetHashCode();
        }

        public static bool operator ==(InstancedComposite x, InstancedComposite y)
        {
            if (ReferenceEquals(x, null)) return ReferenceEquals(y, null);
            if (ReferenceEquals(y, null)) return false;
            return x.InstanceID == y.InstanceID;
        }

        public static bool operator !=(InstancedComposite x, InstancedComposite y)
        {
            return !(x == y);
        }

        public int CompareTo(InstancedComposite other)
        {
            if (other == null) return 1;
            if (ReferenceEquals(this, other)) return 0;

            return InstanceID.CompareTo(other.InstanceID);
        }
        #endregion
    }

    public class Instancing
    {
        /* Filled by the parallel walk and then put back into walk order by OrderInstancesDeterministically.
         * These were ConcurrentBags, whose enumeration order is thread-local and varies run to run - and
         * the order is load-bearing: zone and environment-map assignment are first-arrival state machines
         * over it, and the sound network bake consumes it. Two saves of the same level disagreed on
         * COMMANDS.PAK, SndNodeNetwork.dat and nav_mesh because of it. */
        private List<InstancedEntity> AllEntities = new List<InstancedEntity>();
        private List<InstancedComposite> AllComposites = new List<InstancedComposite>();
        private readonly object _allInstancesLock = new object();

        private List<InstancedComposite> RequiredAssets = new List<InstancedComposite>();
        private InstancedComposite Root = new InstancedComposite();

        private Level _level = null;

        /// <summary>
        /// The renderable instance type a run resolves to, or null when it cannot be classified.
        /// <see cref="Utilities.CalculateRenderableType"/> indexes element 0 and walks every
        /// material's shader, so an incomplete run has to answer "do not know" rather than throw.
        /// </summary>
        private static RenderableInstanceType? SafeRenderableType(List<RenderableElements.Element> elements)
        {
            if (elements == null || elements.Count == 0) return null;
            if (elements[0]?.Material?.Shader == null) return null;
            foreach (RenderableElements.Element e in elements)
                if (e?.Material?.Shader == null) return null;
            try { return elements.CalculateRenderableType(); }
            catch { return null; }
        }

        /// <summary>
        /// Trace every is_shared composite the walk claims or skips. A shared composite is walked
        /// ONCE and the first arrival wins, so which occurrence that is decides which instance ids
        /// the whole subtree below it gets - and those ids are what the shipped MVR and the baked
        /// radiosity are keyed on. Diagnostic only.
        /// </summary>
        public static bool LogSharedSkips = false;

        //Where a composite sits in COMMANDS, for working out what order retail's build saw them in.
        private int PakIndexOf(Composite c)
        {
            if (c == null || _level?.Commands?.Entries == null) return -1;
            return _level.Commands.Entries.IndexOf(c);
        }

        //Remaps declined because they would have moved the mover to a different instance list.
        private int _remapTypeReverts = 0;

        //Entities whose collision template asked for WORLD and BALLISTIC storage on one row, built as WORLD rows (see ProcessEntity)
        private readonly HashSet<(ShortGuid composite, ShortGuid entity)> _worldOnlyEntities = new HashSet<(ShortGuid, ShortGuid)>();
        private readonly List<string> _worldOnlyNames = new List<string>();
        private int _worldOnlyRows = 0;

        private void NoteWorldOnly(InstancedEntity entity)
        {
            System.Threading.Interlocked.Increment(ref _worldOnlyRows);
            ShortGuid composite = entity.Composite?.shortGUID ?? ShortGuid.Invalid;
            lock (_worldOnlyEntities)
            {
                if (!_worldOnlyEntities.Add((composite, entity.Entity.shortGUID)) || _worldOnlyNames.Count >= 5)
                    return;
                string name = null;
                try { name = _level.Commands?.Utils?.GetEntityName(entity.Composite, entity.Entity); }
                catch { }
                _worldOnlyNames.Add((entity.Composite?.name ?? "?") + " :: " + (name ?? entity.Entity.shortGUID.ToByteString()));
            }
        }

        private void ReportWorldOnly()
        {
            if (_worldOnlyRows == 0)
                return;
            string message = _worldOnlyEntities.Count + " collision entit" + (_worldOnlyEntities.Count == 1 ? "y asks" : "ies ask") + " for WORLD and BALLISTIC collision on one row (" + _worldOnlyRows + " placed rows), which the game cannot use: " +
                "they were built as WORLD rows only, so nothing on them gives bullet hits, footstep sounds or the zone the player is in. Give each its ballistic half as retail has it: OpenCAGE's Save & Build offers to " +
                "(once a session), the MCP tool pair_collision does the whole level (dry_run lists them), and set_collision or setting the proxy again in the Resources dialog does one. " + string.Join("; ", _worldOnlyNames) + (_worldOnlyEntities.Count > _worldOnlyNames.Count ? "; ..." : "");
            Warn(message);
        }

        //Creates (or finds) the materials an instance needs that the authored data has no entry for.
        private MaterialFactory _materialFactory = null;

        /* FRONTEND of the same install, loaded only when this level lacks something every level has to
           carry (the required-asset movers) - a level made from scratch before those were seeded. */
        private Level _requiredDonor = null;
        private bool _requiredDonorTried = false;
        private Level RequiredDonor()
        {
            if (_requiredDonorTried)
                return _requiredDonor;
            _requiredDonorTried = true;
            string folder = RequiredMaterials.DonorFolderFor(_level);
            if (folder == null || !System.IO.Directory.Exists(folder) || _level.Filepath == folder.ToUpper())
                return null;
            try
            {
                Level donor = new Level(folder, _level.Global, false) { AbsorbGlobalTextures = _level.AbsorbGlobalTextures };
                donor.Load();
                _requiredDonor = donor;
            }
            catch (Exception e)
            {
                Console.WriteLine("Could not load FRONTEND for the required assets: " + e.Message);
            }
            return _requiredDonor;
        }

        private readonly ConcurrentDictionary<(Entity, Composite), InstancedEntity.EntityTemplate> _parameterCache = new ConcurrentDictionary<(Entity, Composite), InstancedEntity.EntityTemplate>();
        private readonly ConcurrentDictionary<(Composite, ShortGuid), Entity> _entityLookupCache = new ConcurrentDictionary<(Composite, ShortGuid), Entity>();

        private readonly object _resourcesLock = new object();
        private readonly object _physicsMapsLock = new object();
        private readonly object _collisionMapsLock = new object();
        private readonly object _mvrLock = new object();
        private readonly ConcurrentBag<InstancedEntity> _exclusiveMasters = new ConcurrentBag<InstancedEntity>();

        /* Shared composites already claimed. A composite marked is_shared is instanced ONCE and
         * every user links to that one instance, so the FIRST arrival claims it and later ones are
         * skipped - which means the order the root's children are walked in decides which occurrence
         * the whole subtree below it belongs to. See the root ordering in ProcessInstances. */
        private readonly HashSet<ShortGuid> _sharedComposites = new HashSet<ShortGuid>();
        private ShortGuid _globalGUID;

        private static readonly ShortGuid GlobalZoneId = new ShortGuid("01-00-00-00");

        private HavokCollisionTarget _collision;  
        private HavokCollisionTarget _collisionMirror;
        private readonly object _havokLock = new object();

        private sealed class HavokCollisionTarget
        {
            public readonly HavokPackfile Packfile;
            public readonly Dictionary<int, HavokPackfile.CompoundInstance> Prototypes;
            public readonly HavokPackfile.CompoundInstance FlagsPrototype;

            public HavokCollisionTarget(HavokPackfile packfile)
            {
                Packfile = packfile;
                Prototypes = packfile.BeginInstanceRebuild();
                FlagsPrototype = BuildFlagsPrototype(packfile.WorldHostPrimary);
            }

            public HavokPackfile.StaticCompoundShape PrimaryHost => Packfile.WorldHostPrimary;
            public HavokPackfile.StaticCompoundShape SecondaryHost => Packfile.WorldHostSecondary;
            public bool HasWorldHosts => PrimaryHost != null;

            public HavokPackfile.StaticCompoundShape HostFor(CollisionMaps.CollisionFlags mapFlags) => Packfile.WorldHostFor((mapFlags & CollisionMaps.CollisionFlags.WORLD) != 0);

            public void ClearWorldHosts()
            {
                if (PrimaryHost == null)
                    return;
                Packfile.PrepareCompoundForRebuild(PrimaryHost);
                if (SecondaryHost != null && !ReferenceEquals(SecondaryHost, PrimaryHost))
                    Packfile.PrepareCompoundForRebuild(SecondaryHost);
            }

            static HavokPackfile.CompoundInstance BuildFlagsPrototype(HavokPackfile.StaticCompoundShape host)
            {
                if (host == null || host.Instances.Count == 0)
                    return null;
                HavokPackfile.CompoundInstance src = host.Instances[0];
                return new HavokPackfile.CompoundInstance
                {
                    Translation = src.Translation,
                    Rotation = src.Rotation,
                    Scale = src.Scale,
                    FilterInfo = src.FilterInfo,
                    ChildFilterInfoMask = 0xFFFFFFFFu,
                    ShapeDataOffset = src.ShapeDataOffset,
                    ShapeClassName = src.ShapeClassName,
                };
            }
        }

        private readonly List<StateProperties> _states = new List<StateProperties>();
        private readonly List<string> _stateNotes = new List<string>();

        public sealed class StateProperties
        {
            public int StateIndex;
            public Level.State State;

            public Entity ExclusiveMaster;
            public ShortGuid CompositeInstanceId = ShortGuid.Invalid;
            public Resources.Resource Resource;

            public HashSet<HavokPackfile.CompoundInstance> ExcludedCollision = new HashSet<HavokPackfile.CompoundInstance>();

            public string Summary;
        }

        public IReadOnlyList<StateProperties> States => _states;
        public IReadOnlyList<string> StateNotes => _stateNotes;

        /// <summary>Bakers that threw and were skipped; the level kept that system's data from disk.</summary>
        public IReadOnlyList<string> BakeWarnings => _bakeWarnings;
        private readonly List<string> _bakeWarnings = new List<string>();

        /// <summary>
        /// Everything else the pass could not do as asked - a missing required model, a gobo texture
        /// not packed with the level, a shader permutation that would not compile. Each one is an
        /// edit that did not reach the screen, so they go to the caller, not only the console.
        /// </summary>
        public IReadOnlyList<string> Warnings => _warnings;
        private readonly List<string> _warnings = new List<string>();

        private void Warn(string message)
        {
            lock (_warnings) _warnings.Add(message);
            Console.WriteLine("WARNING: " + message);
        }

        /// <summary>Shader permutations this pass compiled because the level did not ship them: mask -> where it came from.</summary>
        public IReadOnlyDictionary<string, string> ShadersGenerated =>
            _materialFactory?.ShadersGeneratedFrom ?? (IReadOnlyDictionary<string, string>)new Dictionary<string, string>();

        /// <summary>Masks that were asked for and could not be built: mask -> compiler error.</summary>
        public IReadOnlyDictionary<string, string> ShaderGenerationErrors =>
            _materialFactory?.ShaderGenerationErrors ?? (IReadOnlyDictionary<string, string>)new Dictionary<string, string>();

        /// <summary>
        /// Compile shader permutations an entity's parameters call for when the level does not ship
        /// them, from the reconstructed masters. Kill switch for measuring against the old behaviour,
        /// which left the instance on its template material and said nothing.
        /// </summary>
        public static bool GenerateMissingShaders = true;

        /// <summary>Emit a per-phase time and heap reading to the console while instancing. Profiling
        /// only - off by default, and the timing calls cost nothing when it is off.</summary>
        public static bool ProfilePhases = false;

        /// <summary>Force a full collection around every phase so the heap readings are live bytes
        /// rather than allocated bytes. Accurate, but it distorts the timings on a large heap.</summary>
        public static bool ProfileForceGC = false;

        private void Phase(string name, Action work)
        {
            if (!ProfilePhases) { work(); return; }
            long before = GC.GetTotalMemory(ProfileForceGC);
            int g0 = GC.CollectionCount(0), g2 = GC.CollectionCount(2);
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            work();
            sw.Stop();
            long after = GC.GetTotalMemory(ProfileForceGC);
            Console.WriteLine("  [phase] " + name.PadRight(22)
                + sw.Elapsed.TotalSeconds.ToString("F2").PadLeft(7) + "s"
                + (ProfileForceGC ? "   live heap " : "   heap ") + (after / 1048576).ToString().PadLeft(5) + "MB"
                + "  (" + ((after - before) / 1048576).ToString("+#;-#;0").PadLeft(6) + "MB)"
                + "   gc " + (GC.CollectionCount(0) - g0) + "/" + (GC.CollectionCount(2) - g2));
        }

        private void RunOptionalBake(string stage, Action bake)
        {
            try
            {
                Phase("bake: " + stage, bake);
            }
            catch (Exception e)
            {
                string message = stage + ": " + e.Message;
                _bakeWarnings.Add(message);
                Console.WriteLine("WARNING: skipped " + message);
            }
        }

        /// <summary>
        /// The collision soup a bake collected this pass, and the key describing the settings that
        /// shaped it. The cover and job-position bakes ask for the same triangles, and collecting
        /// them (and building the ray BVH over them) is seconds a level, so the second bake of a
        /// pass reuses the first one's rather than repeating both.
        /// </summary>
        internal CathodeLib.NavMesh.CollisionNavMeshSoup BakeSoup;
        internal string BakeSoupKey;

        /// <summary>
        /// The first soup collected this pass, kept for its authoring volumes - seeds, walkable
        /// platforms, exclusions, off-mesh links, backstage nodes. Those do not depend on the bake
        /// settings, only on the level and this placement, and collecting them walks every
        /// instanced entity, so every later soup of the pass shares this one's.
        /// </summary>
        internal CathodeLib.NavMesh.CollisionNavMeshSoup BakeAuthoring;

        /// <summary>
        /// World-space boxes from the level's CoverExclusionArea entities: cover generation must skip
        /// anything inside one. Written while instancing, read by <see cref="CathodeLib.NavMesh.CoverBaker"/>.
        /// </summary>
        public readonly List<CathodeLib.NavMesh.CoverBakeSettings.ExclusionBox> CoverExclusionBoxes = new List<CathodeLib.NavMesh.CoverBakeSettings.ExclusionBox>();
        private readonly object _coverExclusionLock = new object();

        /// <summary>
        /// Skip the navmesh / cover / job position / sound network bakes even though their settings are
        /// supplied. For fast lighting-only iteration from test harnesses; the previously saved data for
        /// those systems is left as-is on disk. Not the normal way to turn a bake off - each of the four
        /// is opted into by passing its settings and skipped by passing null.
        /// </summary>
        public static bool SkipAgentBakes = false;

        /// <summary>
        /// Skip the alphalight bake, leaving the loaded data to round-trip. For isolating the
        /// radiosity bake's effect in A/B tests.
        /// </summary>
        public static bool SkipAlphalightBake = false;
 
        /// <summary>
        /// Obsolete. Template FX emitters are never given movers now - retail's own MVR shows isTemplate
        /// is the discriminator. Retained so existing callers still compile; it has no effect.
        /// </summary>
        [Obsolete("Template FX emitters are never emitted; this flag no longer has any effect.")]
        public static bool EmitFxTemplates = true;

        /// <summary>
        /// Emit movers for particle emitters inside REQUIRED_ASSETS composites (weapons, gadgets -
        /// content that spawns as temporary entities at runtime). The ribbon case has always skipped
        /// these; a pre-instanced mover for an emitter the engine expects to instantiate fresh at spawn
        /// is the current suspect for Solace's weapon-spawn fault.
        /// </summary>
        public static bool EmitRequiredAssetParticles = true;

        // Reuse the mover walk without rebuilding any level tables or running the bakes.
        public delegate void SceneVisitor(InstancedEntity entity, List<RenderableElements.Element> renderables,
            HavokPackfile.StaticCompoundShape collision);
        private readonly SceneVisitor _sceneVisitor;

        public static void VisitScene(Level level, SceneVisitor visitor)
        {
            if (visitor == null) throw new ArgumentNullException(nameof(visitor));
            var walk = new Instancing(level, visitor);
            walk.Root.Composite = level.Commands.EntryPoints[0];
            walk.Root.InstanceID = ShortGuid.InstanceGuid;
            walk._globalGUID = level.Commands.EntryPoints[1].shortGUID;
            walk.GenerateInstances(walk.Root.Composite, new EntityPath(), walk.Root, null, null, new List<InstancedAlias>(), false, null);
            foreach (InstancedEntity entity in walk.AllEntities) entity.SettlePlacement();
            using (MaterialRemappingUtils.IndexNamesWhileWalking(level.Materials))
                walk.ProcessInstances(walk.Root, false, false, false, false, false, false);
        }

        private Instancing(Level level, SceneVisitor visitor)
        {
            _level = level;
            _sceneVisitor = visitor;
        }

        public Instancing(Level level, NavMeshBakeSettings navMeshSettings = null, CoverBakeSettings coverSettings = null, RadiosityBakeSettings radiositySettings = null, JobPositionBakeSettings jobPositionSettings = null, AlphalightBakeSettings alphalightSettings = null, SoundNetworkBakeSettings soundSettings = null)
        {
            _level = level;

            //Patch mode (the product default): the census that decides which movers were MOVED or ADDED
            //needs the PRISTINE mover state, harvested before instancing rebuilds the list. Without the
            //snapshots every instancing-manufactured mover whose GUID never joins the retail instance
            //map would count as "new" and be pointlessly rebaked. Keeping the radiosity without a bake
            //re-binds it the same way, so it needs them too.
            if (radiositySettings != null && (radiositySettings.PatchRetailRuntime || radiositySettings.KeepExisting) && level?.Movers?.Entries != null)
            {
                //A level whose own radiosity is empty or fully regenerated starts from the shipped radiosity when the caller
                //can supply it: the snapshots then come from the shipped files, not from the level as loaded
                Radiosity.RadiosityPatcher.TryRestoreShipped(level, radiositySettings, Console.WriteLine);
                if (radiositySettings.RetailModelParams == null)
                    radiositySettings.RetailModelParams = HarvestPristineModelParams(level);
                if (radiositySettings.RetailTransforms == null)
                {
                    var pristineTransforms = new System.Collections.Generic.Dictionary<ulong, System.Numerics.Matrix4x4>();
                    foreach (Movers.MOVER_DESCRIPTOR m in level.Movers.Entries)
                    {
                        if (m.Resource == null)
                            continue;
                        ulong key = ((ulong)m.Resource.composite_instance_id.AsUInt32 << 32) | m.Resource.resource_id.AsUInt32;
                        if (!pristineTransforms.ContainsKey(key))
                            pristineTransforms[key] = m.Transform;
                    }
                    radiositySettings.RetailTransforms = pristineTransforms;
                }
            }

            Phase("GenerateInstances", GenerateInstances);
            //Every instance, link and alias exists now: nothing that places an entity changes after this
            foreach (InstancedEntity entity in AllEntities)
                entity.SettlePlacement();
            if (ProfilePhases)
                Console.WriteLine("  [phase]   -> " + AllEntities.Count + " instanced entities in " + AllComposites.Count + " composite instances");
            Phase("RekeyAccessorySets", RekeyAccessorySets);
            Phase("ProcessInstances", ProcessInstances);
            Phase("BuildStateProperties", BuildStateProperties);
            if (_remapTypeReverts != 0)
                Console.WriteLine("Instancing: kept the authored material on " + _remapTypeReverts +
                                  " mover(s) - the remap would have changed their renderable instance type.");
            ReportWorldOnly();
            Phase("CarryRetailModelParams", CarryRetailModelParams);

            // Each of the four agent bakes is opted into by supplying its settings, the same way
            // the radiosity bake below is. Null means the caller does not want that system rebuilt
            // and whatever is already on disk is left alone - so a save that only touched scripts
            // or textures no longer silently regenerates a level's navmesh, cover, jobs and sound.
            if (!SkipAgentBakes)
            {
                //None of the four changes the collision, and between them they take the world host's triangles about ten
                //times under different skip sets - so each root instance's triangles are cut once (HavokPackfile.BuildBakeMesh)
                HavokPackfile bakeCollision = level.Collision;
                bakeCollision?.BeginBakeMeshSharing();
                try
                {
                    if (navMeshSettings != null)
                        RunOptionalBake("navmesh", () => NavMeshBaker.BakeLevel(level, this, navMeshSettings, Console.WriteLine));
                    if (coverSettings != null)
                        RunOptionalBake("cover", () => CoverBaker.BakeLevel(level, this, coverSettings));
                    if (jobPositionSettings != null)
                        RunOptionalBake("job positions", () => JobPositionBaker.BakeLevel(level, jobPositionSettings, Console.WriteLine, this));
                    if (soundSettings != null)
                        RunOptionalBake("sound networks", () => SoundNodeNetworkGenerator.Generate(level, AllEntities, soundSettings, Console.WriteLine));
                }
                finally
                {
                    bakeCollision?.EndBakeMeshSharing();
                }
            }

            if (!SkipAlphalightBake)
                RunOptionalBake("alphalight", () => AlphalightBaker.BakeLevel(level, alphalightSettings, Console.WriteLine));
            Phase("ApplyAlphaLightConstants", ApplyAlphaLightConstants);

            if (radiositySettings != null)
            {
                //A level with no static geometry yet (a fresh one, before anything is placed) has nothing
                //to light: the baker clears the radiosity files and says so in its result, and the save
                //must then leave them cleared rather than write the empty in-memory objects. A bake
                //failure still propagates, so a level with a retail bake underneath is never saved over
                //with half of one.
                RadiosityBaker.BakeResult radiosity = null;
                Phase("bake: radiosity", () => radiosity = RadiosityBaker.BakeLevel(level, this, radiositySettings, Console.WriteLine));
                RadiosityCleared = radiosity != null && radiosity.NothingToBake;
                RadiosityResult = radiosity;

                if (_level.Patched)
                    Utilities.ClearRadiosityPatchOnDisk(_level);
            }
            else if (!SkipRadiosityClear)
            {
                Utilities.ClearRadiosityOnDisk(_level);
            }
        }

        /// <summary>
        /// True when radiosity was requested but the level held no static geometry to light, so the
        /// baker cleared the radiosity files instead. <see cref="Level.SaveInstanced"/> must not write
        /// the in-memory radiosity objects over that.
        /// </summary>
        public bool RadiosityCleared { get; private set; }

        /// <summary>What the radiosity bake did (null when it was not asked for): baked, patched, or kept without a bake.</summary>
        public RadiosityBaker.BakeResult RadiosityResult { get; private set; }

        /// <summary>
        /// Do not blank the level's radiosity files when instancing without radiosity settings.
        /// Constructing an Instancing WRITES TO DISK - it empties RADIOSITY_RUNTIME.BIN and deletes
        /// RADIOSITY_INSTANCE_MAP.TXT - even though nothing asked it to save. Anything that instances a
        /// level only to read the result must set this first, or it destroys the copy it is measuring.
        /// </summary>
        public static bool SkipRadiosityClear = false;

        /// <summary>
        /// Swap every mover's primary and secondary zone when it has two.
        /// </summary>
        public static bool SwapTwoZoneMoverOrder = false;

        /// <summary>
        /// The value written to every mover's <c>Flags.RequiresScript</c>.
        /// </summary>
        public static bool MoverRequiresScript = true;

        // -----
        //todo - remove these!! - for test code in opencage app.
        public Level Level => _level;
        public IEnumerable<InstancedEntity> GeneratedEntities => AllEntities;
        public IEnumerable<InstancedComposite> GeneratedComposites => AllComposites;
        public IReadOnlyList<InstancedComposite> RequiredAssetInstances => RequiredAssets;
        public InstancedComposite LevelRoot => Root;
        public Dictionary<ShortGuid, (ShortGuid Primary, ShortGuid Secondary)> GetDualZoneAssignmentsByCompositeInstance()
        {
            var result = new Dictionary<ShortGuid, (ShortGuid Primary, ShortGuid Secondary)>();
            foreach (InstancedComposite composite in AllComposites)
            {
                if (composite.Entities == null)
                    continue;
                foreach (InstancedEntity entity in composite.Entities)
                {
                    if (entity.PrimaryZone == ShortGuid.Invalid && entity.SecondaryZone == ShortGuid.Invalid)
                        continue;
                    result[composite.InstanceID] = (entity.PrimaryZone, entity.SecondaryZone);
                    break;
                }
            }
            return result;
        }
        public Dictionary<ShortGuid, ShortGuid> GetZoneAssignmentsByCompositeInstance()
        {
            var result = new Dictionary<ShortGuid, ShortGuid>();
            foreach (InstancedComposite composite in AllComposites)
            {
                if (composite.Entities == null)
                    continue;
                foreach (InstancedEntity entity in composite.Entities)
                {
                    if (entity.PrimaryZone == ShortGuid.Invalid)
                        continue;
                    result[composite.InstanceID] = entity.PrimaryZone;
                    break;
                }
            }
            return result;
        }
        // -----

        private void GenerateInstances()
        {
            _globalGUID = _level.Commands.EntryPoints[1].shortGUID;

            List<Composite> requiredAssets = new List<Composite>();
            void AddRequired(Composite composite)
            {
                if (composite != null && !requiredAssets.Contains(composite))
                    requiredAssets.Add(composite);
            }

            AddRequired(_level.Commands.Entries.FirstOrDefault(o => o.name.ToUpper() == "GLOBAL"));
            AddRequired(_level.Commands.Entries.FirstOrDefault(o => o.name.ToUpper() == "PAUSEMENU"));
            AddRequired(_level.Commands.Entries.FirstOrDefault(o => o.name.ToUpper().Replace("/", "\\") == "REQUIRED_ASSETS\\JOBS\\INTERNAL\\SEARCHTARGETJOB\\SEARCHTARGETJOB"));
            foreach (Composite composite in _level.Commands.Entries)
            {
                if (composite.name.ToUpper().Replace("/", "\\").StartsWith("REQUIRED_ASSETS\\"))
                    AddRequired(composite);
            }

            foreach (Composite requiredAsset in requiredAssets)
            {
                InstancedComposite instancedRequiredAsset = new InstancedComposite()
                {
                    Composite = requiredAsset,
                    InstanceID = requiredAsset.shortGUID
                };
                RequiredAssets.Add(instancedRequiredAsset);
            }

            Root = new InstancedComposite()
            {
                Composite = _level.Commands.EntryPoints[0],
                InstanceID = ShortGuid.InstanceGuid
            };

            /* The required assets and the level are separate trees - no alias, link or parent crosses between them - and each
             * is generated as sibling composites always are, concurrently: one after another, the small required-asset trees
             * kept most cores idle for the first second. The order they end up in is fixed below, as before, and a failure is
             * reported as the sequence would have met it: the first tree's, required assets first, unwrapped. */
            List<InstancedComposite> trees = new List<InstancedComposite>(RequiredAssets);
            trees.Add(Root);
            Exception[] failures = new Exception[trees.Count];
            Parallel.For(0, trees.Count, i =>
            {
                InstancedComposite tree = trees[i];
                try { GenerateInstances(tree.Composite, new EntityPath(), tree, null, null, new List<InstancedAlias>(), false, null); }
                catch (Exception e) { failures[i] = e; }
            });
            foreach (Exception failure in failures)
                if (failure != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            OrderInstancesDeterministically();
        }

        /// <summary>
        /// Move CHARACTERACCESSORYSETS rows onto the composite instances their characters are placed in now.
        /// </summary>
        private void RekeyAccessorySets()
        {
            List<CharacterAccessorySets.CharacterAttributes> rows = _level.AccessorySets?.Entries;
            if (rows == null || rows.Count == 0)
                return;

            HashSet<ShortGuid> characters = new HashSet<ShortGuid>();
            foreach (CharacterAccessorySets.CharacterAttributes row in rows)
                if (row?.character != null)
                    characters.Add(row.character.entity_id);

            //Walk order, so the same level always re-keys the same way
            List<InstancedEntity> placed = new List<InstancedEntity>();
            HashSet<(ShortGuid, ShortGuid)> instanced = new HashSet<(ShortGuid, ShortGuid)>();
            foreach (InstancedEntity entity in AllEntities)
            {
                if (entity?.Entity == null || entity.ThisCompositeInstance == null || !characters.Contains(entity.Entity.shortGUID))
                    continue;
                if (instanced.Add((entity.Entity.shortGUID, entity.ThisCompositeInstance.InstanceID)))
                    placed.Add(entity);
            }

            Dictionary<(ShortGuid, ShortGuid), CharacterAccessorySets.CharacterAttributes> stale = new Dictionary<(ShortGuid, ShortGuid), CharacterAccessorySets.CharacterAttributes>();
            HashSet<(ShortGuid, ShortGuid)> keyed = new HashSet<(ShortGuid, ShortGuid)>();
            foreach (CharacterAccessorySets.CharacterAttributes row in rows)
            {
                if (row?.character == null)
                    continue;
                (ShortGuid, ShortGuid) key = (row.character.entity_id, row.character.composite_instance_id);
                keyed.Add(key);
                if (!instanced.Contains(key) && !stale.ContainsKey(key))
                    stale.Add(key, row);
            }
            if (stale.Count == 0)
                return;

            int moved = 0, repeated = 0;
            HashSet<CharacterAccessorySets.CharacterAttributes> used = new HashSet<CharacterAccessorySets.CharacterAttributes>();
            foreach (InstancedEntity entity in placed)
            {
                ShortGuid character = entity.Entity.shortGUID;
                ShortGuid instance = entity.ThisCompositeInstance.InstanceID;
                if (keyed.Contains((character, instance)))
                    continue;

                //The composite-instance hops from the level root down to the character, then their suffixes, longest first
                List<ShortGuid> hops = new List<ShortGuid>();
                for (InstancedComposite composite = entity.ThisCompositeInstance; composite?.Opener?.Entity != null; composite = composite.Opener.ThisCompositeInstance)
                    hops.Insert(0, composite.Opener.Entity.shortGUID);
                for (int skip = 1; skip <= hops.Count; skip++)
                {
                    ShortGuid wasKeyedAs = hops.GetRange(skip, hops.Count - skip).GenerateCompositeInstanceID(false);
                    if (!stale.TryGetValue((character, wasKeyedAs), out CharacterAccessorySets.CharacterAttributes row))
                        continue;
                    if (used.Add(row))
                    {
                        moved++;
                    }
                    else
                    {
                        row = row.Copy();
                        rows.Add(row);
                        repeated++;
                    }
                    row.character = new EntityHandle() { entity_id = character, composite_instance_id = instance };
                    keyed.Add((character, instance));
                    break;
                }
            }
            if (moved != 0 || repeated != 0)
                Console.WriteLine("Instancing: re-keyed " + moved + " character accessory set(s) to where their characters are placed" + (repeated == 0 ? "" : ", and repeated " + repeated + " for further placements of the same content") + ".");
        }

        /// <summary>
        /// Put the instance lists back into walk order - required assets first, then the root, each
        /// composite followed by the composites its own entities open. The parallel walk builds the
        /// same tree every time; only the order things land in the lists varies, so a sequential
        /// descent over the finished tree recovers the order a single-threaded walk would have given.
        /// </summary>
        private void OrderInstancesDeterministically()
        {
            List<InstancedComposite> composites = new List<InstancedComposite>(AllComposites.Count);
            List<InstancedEntity> entities = new List<InstancedEntity>(AllEntities.Count);
            //By reference: InstancedComposite equates on InstanceID, and a shared composite deliberately
            //carries the same ID on every occurrence, so value equality would drop all but the first.
            HashSet<InstancedComposite> seen = new HashSet<InstancedComposite>(InstanceReference.Default);

            foreach (InstancedComposite required in RequiredAssets)
                Descend(required, composites, entities, seen);
            Descend(Root, composites, entities, seen);

            //Nothing should be unreachable, but never drop an instance over an ordering change.
            foreach (InstancedComposite composite in AllComposites)
            {
                if (!seen.Add(composite)) continue;
                composites.Add(composite);
                entities.AddRange(composite.Entities);
            }

            AllComposites = composites;
            AllEntities = entities;
        }

        private sealed class InstanceReference : IEqualityComparer<InstancedComposite>
        {
            public static readonly InstanceReference Default = new InstanceReference();
            public bool Equals(InstancedComposite x, InstancedComposite y) { return ReferenceEquals(x, y); }
            public int GetHashCode(InstancedComposite obj) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj); }
        }

        private void Descend(InstancedComposite composite, List<InstancedComposite> composites,
                             List<InstancedEntity> entities, HashSet<InstancedComposite> seen)
        {
            if (composite == null || !seen.Add(composite))
                return;

            composites.Add(composite);
            entities.AddRange(composite.Entities);
            foreach (InstancedEntity entity in composite.Entities)
                Descend(entity.ChildCompositeInstance, composites, entities, seen);
        }

        private void ProcessInstances()
        {
            if (Root?.Composite == null)
                throw new Exception("Call GenerateInstances first");

            //TEMPORARY TEST CODE - need to actually figure out how frozen is applied rather than doing this best-guess
            _applyDefaultFrozen = ShouldApplyFrozen(_level.CollisionMaps.Entries);

            //Prep and clear Havok data
            /* A COLLISION.MAP row names an instance by its slot in the host compound, so one file
             * decides the numbering and the other width has to be built to match it slot for slot.
             * PC ships both and the 32-bit one leads; the mobile and Switch builds ship only 64, and
             * that one leads instead - there is nothing to mirror it to. */
            HavokPackfile collision32 = _level.CollisionHKX != null && _level.CollisionHKX.Loaded ? _level.CollisionHKX : null;
            HavokPackfile collision64 = _level.CollisionHKX64 != null && _level.CollisionHKX64.Loaded ? _level.CollisionHKX64 : null;

            _collision = collision32 != null ? new HavokCollisionTarget(collision32)
                : collision64 != null ? new HavokCollisionTarget(collision64) : null;
            _collision?.ClearWorldHosts();

            _collisionMirror = collision32 != null && collision64 != null ? new HavokCollisionTarget(collision64) : null;
            _collisionMirror?.ClearWorldHosts();

            //Snapshot everything the carries need BEFORE any table is cleared - the resource
            //table snapshot read an empty list when this ran after the clears.
            Phase("  snapshot", SnapshotModelParams);

            //Clear other various bits we'll re-write
            _level.Resources.Entries.Clear();
            _level.PhysicsMaps.Entries.Clear();
            // NOTE: RenderableElements is deliberately NOT cleared. Indices into it are held by systems
            // this pass does not renumber, so clearing it and rebuilding renumbered every entry underneath
            // them - the engine then read a character's renderable run out of range and faulted.
            // EnsureRegistered reuses identical runs, so appending keeps it at retail's size.
            _level.SoundEnvironmentData.Entries.Clear();
            while (!_exclusiveMasters.IsEmpty)
                _exclusiveMasters.TryTake(out _);

            //First 12 movers are required assets used by various things like particle systems, etc - keep them!
            //If building a level from scratch I'll need to add these somehow - store them? They're the same everywhere.
            //Before the old list goes: keep every environment mover's MODEL_PARAMS lightmap transform,
            //keyed by resource GUID. Instancing rebuilds movers from Commands and cannot compute this -
            //it is bake output - so without carrying it every rebuilt wall samples a wrong atlas region.
            //A full radiosity bake rewrites these afterwards, so carrying is harmless there.
            //the table clears above.
            /* Only movers that really are the required-asset block (no entity, no resource, required
               models only - see RequiredMovers) are kept. This used to keep whatever the first twelve
               were: on a level made from scratch, which never had the block, that was the first twelve
               things placed - kept on every save whatever the script said, so a deleted floor stayed in
               the game and the lights and FX among them were drawn twice (kept, and rebuilt). A level
               without the block is given FRONTEND's, the level every new one is made from. */
            List<Movers.MOVER_DESCRIPTOR> requiredAssets = RequiredMovers.Head(_level.Movers.Entries, _level.Models);
            if (requiredAssets.Count != RequiredMovers.Count)
            {
                int dropped = Math.Min(RequiredMovers.Count, _level.Movers.Entries.Count) - requiredAssets.Count;
                Level donor = RequiredDonor();
                List<Movers.MOVER_DESCRIPTOR> imported = donor == null ? new List<Movers.MOVER_DESCRIPTOR>() : RequiredMovers.ImportFrom(_level, donor);
                if (imported.Count == RequiredMovers.Count)
                {
                    requiredAssets = imported;
                    Console.WriteLine("Imported the " + RequiredMovers.Count + " required-asset movers from FRONTEND (the head held " + (RequiredMovers.Count - dropped) + ").");
                }
                else
                    Warn("this level has no required-asset movers at the head of MODELS.MVR and they could not be taken from FRONTEND.");
            }
            _level.Movers.Entries = requiredAssets;

            //Each entity with a collision mapping associated with it provides a 'template' version which has no instancing info.
            //Clear out the whole maps list and then add those back in before we add the instanced ones. Note there's also 18 empty ones in each level, so add those too.
            _level.CollisionMaps.Entries.Clear();
            for (int i = 0; i < 18; i++)
                _level.CollisionMaps.Entries.Add(new CollisionMaps.COLLISION_MAPPING());
            foreach (Composite composite in _level.Commands.Entries)
            {
                foreach (FunctionEntity function in composite.functions)
                {
                    ResourceReference resource = function.GetResource(ResourceType.COLLISION_MAPPING, true);
                    if (resource?.CollisionMapping == null)
                        continue;

                    _level.CollisionMaps.Entries.Add(resource.CollisionMapping);
                }
            }

            //Now calculate linked entity logic - zone and environment map assignment. Both resolve link paths through the same
            //composite instances thousands of times and neither changes an instance's entity list, so those lists are indexed
            //by GUID while they run (FirstEntityWithGuid)
            _pathIndex = new Dictionary<object, Dictionary<ShortGuid, InstancedEntity>>(new ReferenceEqualityComparer());
            try
            {
                Phase("  zones", CalculateZones);
                Phase("  envmaps", CalculateEnvironmentMaps);
            }
            finally
            {
                _pathIndex = null;
            }

            //The required models are indexed positionally by the engine and everything below
            //points at them by position, so make sure nothing has shuffled them out of the head.
            List<RequiredModels.Model> missingRequired;
            if (RequiredModels.EnsureOrdered(_level.Models, out missingRequired))
                Console.WriteLine("Restored the required models to the head of the model pak.");
            foreach (RequiredModels.Model missingModel in missingRequired)
                Warn("this level is missing required model " + missingModel + ".");

            /* The engine's material block (see RequiredMaterials) is positional too. A level made from
               scratch before it was seeded has none of it and renders black; FRONTEND of the same install
               always carries it, so it is taken from there rather than left to be found in-game. */
            List<string> missingMaterials = RequiredMaterials.Missing(_level.Materials);
            if (missingMaterials.Count != 0)
            {
                Materials donor = _requiredDonor?.Materials;
                if (donor == null)
                {
                    try { donor = RequiredMaterials.LoadTable(RequiredMaterials.DonorFolderFor(_level), _level.Global); }
                    catch (Exception e) { Console.WriteLine("Could not read the required materials from FRONTEND: " + e.Message); }
                }
                if (donor != null)
                {
                    RequiredMaterials.Import(_level.Materials, donor);
                    Console.WriteLine("Imported " + (missingMaterials.Count - RequiredMaterials.Missing(_level.Materials).Count) + " required material(s) from FRONTEND.");
                }
            }
            if (RequiredMaterials.EnsureOrdered(_level.Materials, _level.Shaders, out missingMaterials))
                Console.WriteLine("Restored the required materials to the head of the material table.");
            foreach (string missingMaterial in missingMaterials)
                Warn("this level is missing required material " + missingMaterial + " - the game renders nothing without the block.");

            //A port before CompositePorter renumbered them left imported models naming the source's compounds
            RepairSubmeshCollisionProxies();

            //Materials an instance needs but the authored data doesn't hold - see MaterialFactory.
            _materialFactory = new MaterialFactory(_level);
            _materialFactory.GenerateMissingShaders = GenerateMissingShaders;

            //Do the instancing!
            _sharedComposites.Clear();
            //FX movers claim a renderable run each, reusing the ones a previous save left behind.
            _level.RenderableElements?.ResetDuplicateRunReuse();
            using (MaterialRemappingUtils.IndexNamesWhileWalking(_level.Materials))
                Phase("  walk", () => ProcessInstances(Root, false, false, false, false, false, false));

            if (_materialFactory.MaterialsCreated != 0 || _materialFactory.TexturesNotFound != 0)
            {
                Console.WriteLine("Instanced materials: created " + _materialFactory.MaterialsCreated +
                                  ", reused " + _materialFactory.MaterialsReused +
                                  (_materialFactory.TexturesNotFound != 0
                                      ? ", " + _materialFactory.TexturesNotFound + " gobo texture(s) unresolved"
                                      : ""));
                foreach (KeyValuePair<string, string> unresolved in _materialFactory.UnresolvedTextures)
                    Warn("gobo texture not packed with this level: " + unresolved.Key +
                         (unresolved.Value == "" ? "" : "  (first requested by " + unresolved.Value + ")"));
            }

            //Permutations the level never shipped, compiled from the reconstructed masters. A mask that
            //could not be built is not fatal - the instance keeps its template material - but it does
            //mean an entity parameter did not reach the screen, so it is worth saying out loud.
            if (_materialFactory.ShadersGenerated != 0)
            {
                Console.WriteLine("Compiled " + _materialFactory.ShadersGenerated + " shader permutation(s) this level does not ship:");
                foreach (KeyValuePair<string, string> made in _materialFactory.ShadersGeneratedFrom)
                    Console.WriteLine("  " + made.Key + "  <- " + made.Value);
            }
            foreach (KeyValuePair<string, string> failed in _materialFactory.ShaderGenerationErrors)
                Warn("no shader for " + failed.Key + " - " + failed.Value + "; the instance keeps its template material");
            if (!GenerateMissingShaders)
                foreach (KeyValuePair<string, int> missing in _materialFactory.MissingPermutations)
                    Warn("shader generation is off and this level does not ship " + missing.Key + " (wanted by " + missing.Value + " instance(s))");

            //Re-write Commands-only (not instanced) REDs back to REDs since we cleared it out earlier
            Phase("  commandsREDs", PopulateCommandsREDs);

            //Rebuild Havok data
            Phase("  havok rows", ApplyHavokUserRows);
            //A level ported before the user-data clamp stopped rebuilding compounds carries the broken trees it
            //made; queued before the commit so the hosts are built from the repaired domains
            Phase("  havok repair", () => { RepairShrunkCompounds(_collision?.Packfile); RepairShrunkCompounds(_collisionMirror?.Packfile); });
            Phase("  havok commit", () => { _collision?.Packfile.CommitInstanceRebuild(); _collisionMirror?.Packfile.CommitInstanceRebuild(); });

            //Placing geometry on a host widens the key space its children can produce.
            _collision?.Packfile.RefreshCompoundShapeKeyBits();
            _collisionMirror?.Packfile.RefreshCompoundShapeKeyBits();

            //Regenerate level states (navmesh, cover, etc)
            Phase("  masterStates", BuildExclusiveMasterStates);

            //Rebuild the BVH for lights
            Phase("  lightBVH", () => _level.Lights.RebuildFromMovers(_level.Movers));

            //Rebuild the BVH for occluder triangles (CA_OCCLUSION_CULLING meshes)
            Phase("  occluderBVH", () => _level.OccluderTriangleBVH.RebuildFromMovers(_level.Movers));
        }

        private void BuildStateProperties()
        {
            _states.Clear();
            _stateNotes.Clear();
            if (_level?.StateResources == null)
                return;

            ExclusiveMasterNavFilter filter = ExclusiveMasterNavFilter.Build(_level);
            _stateNotes.AddRange(filter.Notes);

            for (int i = 0; i < _level.StateResources.Count; i++)
            {
                Level.State state = _level.StateResources[i];
                ExclusiveMasterNavFilter.StateSkipSet skip = filter.GetSkipSetForState(i, state);
                _states.Add(new StateProperties
                {
                    StateIndex = i,
                    State = state,
                    ExclusiveMaster = state?.ExclusiveMaster,
                    CompositeInstanceId = state?.CompositeInstanceId ?? ShortGuid.Invalid,
                    Resource = state?.Resource,
                    ExcludedCollision = skip.Exclude,
                    Summary = skip.Summary
                });
            }
        }

        void PopulateCommandsREDs()
        {
            if (_level.RenderableElements == null)
                return;

            for (int i = 0; i < _level.Movers.Entries.Count; i++)
            {
                Movers.MOVER_DESCRIPTOR mvr = _level.Movers.Entries[i];
                if (mvr?.RenderableElements == null || mvr.RenderableElements.Count == 0)
                    continue;
                mvr.RenderableElements = _level.RenderableElements.EnsureRegistered(mvr.RenderableElements);
            }

            if (_level.Commands?.Entries == null)
                return;

            foreach (Composite composite in _level.Commands.Entries)
            {
                if (composite?.functions == null)
                    continue;
                foreach (FunctionEntity function in composite.functions)
                {
                    ResourceReference resource = function.GetResource(ResourceType.RENDERABLE_INSTANCE, true);
                    if (resource?.RenderableInstance == null || resource.RenderableInstance.Count == 0)
                        continue;
                    resource.RenderableInstance = _level.RenderableElements.EnsureRegistered(resource.RenderableInstance);
                }
            }
        }

        //Havok 'user data' looks up the collision map, so write the indexes now its populated
        void ApplyHavokUserRows()
        {
            List<CollisionMaps.COLLISION_MAPPING> rows = _level.CollisionMaps.Entries;
            var stamped = new HashSet<HavokPackfile.CompoundInstance>();
            //CompoundInstance.Index is an IndexOf over its owner's whole slot list, and every row asks it - 28k rows into a
            //28k-slot host on HAB_Airport. Each owner's slots are indexed once instead; nothing below changes a slot list
            var slotsOf = new Dictionary<HavokPackfile.StaticCompoundShape, Dictionary<HavokPackfile.CompoundInstance, int>>();

            for (int i = 0; i < rows.Count; i++)
            {
                HavokPackfile.CompoundInstance instance = rows[i].CollisionInstance;
                if (instance == null)
                    continue;

                instance.UserData = (ulong)i;
                stamped.Add(instance);

                //Whichever width leads, the other has to carry the same row index on the same slot
                HavokPackfile.StaticCompoundShape hostMirror = _collisionMirror?.HostFor(rows[i].Flags);
                int slot = SlotOf(instance, slotsOf);
                if (hostMirror != null && slot >= 0 && slot < hostMirror.Instances.Count)
                    hostMirror.Instances[slot].UserData = (ulong)i;
            }

            /* The stamping above only reaches the instances a row points at. A world host instance's UserData is the
             * COLLISION.MAP row the engine reports for a hit on it, so one left past the end of the table is pointed
             * at row 0. Only the hosts: a template proxy's instances carry a material index instead (LEVEL_MODELS.MTL),
             * which Level.Save keeps right - zeroing those whenever they exceeded the row count put every proxy made for
             * a late material on FALLBACK_MATERIAL on a level with more materials than rows (Nov 2026). */
            ClampInstanceUserData(_collision?.Packfile, rows.Count);
            ClampInstanceUserData(_collisionMirror?.Packfile, rows.Count);

            //todo - i think maybe navmesh barrier uses a different id system?

            int orphans = CountUnstamped(_collision?.PrimaryHost, stamped) + CountUnstamped(_collision?.SecondaryHost, stamped);
            if (orphans > 0)
                Console.WriteLine("  WARNING: {0} Havok instances have no COLLISION.MAP row (zone lookup will miss)", orphans);
        }

        /// <summary>
        /// <see cref="HavokPackfile.CompoundInstance.Index"/>, from an index of the owner's slots built on first ask: the first
        /// slot holding the instance (by reference, as IndexOf), -1 for none. Valid while no slot list changes.
        /// </summary>
        static int SlotOf(HavokPackfile.CompoundInstance instance,
                          Dictionary<HavokPackfile.StaticCompoundShape, Dictionary<HavokPackfile.CompoundInstance, int>> slotsOf)
        {
            HavokPackfile.StaticCompoundShape owner = instance.Owner;
            if (owner == null)
                return -1;
            if (!slotsOf.TryGetValue(owner, out Dictionary<HavokPackfile.CompoundInstance, int> slots))
            {
                List<HavokPackfile.CompoundInstance> list = owner.Instances;
                slots = new Dictionary<HavokPackfile.CompoundInstance, int>(list.Count);
                for (int s = 0; s < list.Count; s++)
                    if (list[s] != null && !slots.ContainsKey(list[s]))
                        slots.Add(list[s], s);
                slotsOf.Add(owner, slots);
            }
            return slots.TryGetValue(instance, out int slot) ? slot : -1;
        }

        /// <summary>
        /// Point any world host instance whose collision row index is outside the table at row 0. It reports the
        /// wrong row, but it no longer reads off the end. Template proxies are left alone: their userData is a
        /// material's index, not a row's (see Level.SaveTemplateMaterials).
        /// </summary>
        static void ClampInstanceUserData(HavokPackfile packfile, int rowCount)
        {
            if (packfile == null || rowCount <= 0)
                return;

            /* In place. UserData lives in the instance record, which HavokPackfile.WriteBackCompoundInstances
               writes for every compound on save; nothing else about the compound depends on it. This used to
               rebuild the compound to change it, and the rebuild re-derives the compound's domain and BVH -
               for a per-mesh proxy (mesh children the tree builder could not size) that came out as a 1 m
               cube at the origin, so ballistics and thrown objects only registered where a ray happened to
               cross it (issue 706: a ported desk top, the source level's indices out of range here). */
            int clamped = 0;
            for (int c = 0; c < packfile.StaticCompoundShapes.Count; c++)
            {
                HavokPackfile.StaticCompoundShape compound = packfile.StaticCompoundShapes[c];
                if (!packfile.IsWorldHost(compound))
                    continue;
                for (int i = 0; i < compound.Instances.Count; i++)
                {
                    if (compound.Instances[i].UserData < (ulong)rowCount)
                        continue;
                    compound.Instances[i].UserData = 0;
                    clamped++;
                }
            }

            if (clamped != 0)
                Console.WriteLine("  Repointed {0} compound instance(s) carrying a collision row index outside this level's table", clamped);
        }

        /// <summary>
        /// Rebuild the BVH of any compound whose domain does not contain what its instances really occupy -
        /// the mark ClampInstanceUserData used to leave on ported per-mesh proxies (a 1 m cube at the
        /// origin standing in for the mesh). The builder now sizes mesh children from their own bounds, so
        /// the rebuild comes out right; compounds that are already right are left byte for byte alone.
        /// </summary>
        static void RepairShrunkCompounds(HavokPackfile packfile)
        {
            if (packfile == null)
                return;

            //A compound already waiting to be rebuilt (the world hosts) is rebuilt anyway, and re-adding its
            //instances here would double them
            var repair = new HashSet<HavokPackfile.StaticCompoundShape>();
            //Every compound's test looks its children up by data offset, and nothing in this sweep changes one, so that
            //lookup is built once rather than once per compound (O(n^2): ~0.9 s and ~570 MB of garbage on HAB_Airport)
            Dictionary<uint, HavokPackfile.StaticCompoundShape> shapeByOffset = packfile.ShapesByOffset();
            foreach (HavokPackfile.StaticCompoundShape compound in packfile.StaticCompoundShapes)
                if (compound.Instances.Count != 0 && !packfile.IsPendingRebuild(compound) && packfile.DomainMissesChildren(compound, shapeByOffset))
                    repair.Add(compound);
            if (repair.Count == 0)
                return;
            int shrunk = repair.Count;

            /* Whatever instances a repaired compound sized its leaf for it from the broken domain, whether or
               not its own overall domain happens to be big enough - so those are rebuilt too, all the way up */
            bool grew;
            do
            {
                grew = false;
                var offsets = new HashSet<uint>(repair.Select(o => o.DataOffset));
                foreach (HavokPackfile.StaticCompoundShape compound in packfile.StaticCompoundShapes)
                {
                    if (repair.Contains(compound) || compound.Instances.Count == 0 || packfile.IsPendingRebuild(compound))
                        continue;
                    if (compound.Instances.Any(o => offsets.Contains(o.ShapeDataOffset)) && repair.Add(compound))
                        grew = true;
                }
            } while (grew);

            //Queued for the commit that follows, which builds children before the compounds holding them
            foreach (HavokPackfile.StaticCompoundShape compound in repair)
            {
                List<HavokPackfile.CompoundInstance> saved = new List<HavokPackfile.CompoundInstance>(compound.Instances);
                packfile.PrepareCompoundForRebuild(compound);
                foreach (HavokPackfile.CompoundInstance instance in saved)
                    compound.AddInstance(instance);
            }
            Console.WriteLine("  Rebuilding the collision tree of {0} compound(s) whose bounds did not hold their shapes ({1} holding them)", shrunk, repair.Count - shrunk);
        }

        /// <summary>
        /// Retail keeps every model submesh's CollisionProxyIndex equal to the proxy its ModelReference's
        /// collision mapping uses (all 1,353 on TECH_RND_HZDLAB, all 904 on BSP_Torrens). A submesh that
        /// disagrees - carried across by a port from the source level's numbering, often naming a compound
        /// this level does not even have - takes its mapping's proxy, when every ModelReference drawing it
        /// agrees on which that is.
        /// </summary>
        void RepairSubmeshCollisionProxies()
        {
            if (_level.Commands == null || _level.CollisionHKX == null)
                return;

            //By reference: Submesh compares by value, and two models can hold identical ones
            var wanted = new Dictionary<object, (Models.CS2.Component.LOD.Submesh Submesh, HashSet<int> Proxies)>(new ReferenceEqualityComparer());
            foreach (Composite composite in _level.Commands.Entries)
            {
                if (composite?.functions == null) continue;
                foreach (FunctionEntity function in composite.functions)
                {
                    if (!function.function.IsFunctionType || function.function.AsFunctionType != FunctionType.ModelReference) continue;
                    if (!(function.GetParameter("resource")?.content is cResource resource) || resource.value == null) continue;
                    List<RenderableElements.Element> renderables = null;
                    CollisionMaps.COLLISION_MAPPING mapping = null;
                    foreach (ResourceReference reference in resource.value)
                    {
                        if (reference.resource_type == ResourceType.RENDERABLE_INSTANCE) renderables = reference.RenderableInstance;
                        else if (reference.resource_type == ResourceType.COLLISION_MAPPING) mapping = reference.CollisionMapping;
                    }
                    if (renderables == null || mapping == null || mapping.CollisionProxyIndex < 0) continue;
                    foreach (RenderableElements.Element element in renderables)
                    {
                        if (element?.Model == null || element.Model.CollisionProxyIndex < 0) continue;
                        if (!wanted.TryGetValue(element.Model, out var entry))
                            wanted[element.Model] = entry = (element.Model, new HashSet<int>());
                        entry.Proxies.Add(mapping.CollisionProxyIndex);
                    }
                }
            }

            int repaired = 0;
            foreach (var entry in wanted.Values)
            {
                if (entry.Proxies.Count != 1) continue;
                int index = entry.Proxies.First();
                if (entry.Submesh.CollisionProxyIndex == index) continue;
                entry.Submesh.CollisionProxyIndex = index;
                repaired++;
            }
            if (repaired != 0)
                Console.WriteLine("Pointed " + repaired + " model submesh(es) at the collision proxy their own mapping uses.");
        }

        static int CountUnstamped(HavokPackfile.StaticCompoundShape host, HashSet<HavokPackfile.CompoundInstance> stamped)
        {
            if (host == null)
                return 0;
            int count = 0;
            for (int i = 0; i < host.Instances.Count; i++)
                if (!stamped.Contains(host.Instances[i]))
                    count++;
            return count;
        }

        //Creates a new instance for a Havok proxy
        HavokPackfile.CompoundInstance AllocateHavokCompoundInstance(InstancedEntity entity, HavokPackfile.StaticCompoundShape collisionProxy, CollisionMaps.CollisionFlags mapFlags)
        {
            if (_collision == null || collisionProxy == null)
                return null;

            //A proxy a collision compaction removed (CollisionCompactor: ordinal -1, no payload offset) - an undo past the compaction
            //brought back an entity naming it. No collision, rather than a host instance pointing at whatever sits there now.
            if (collisionProxy.ProxyIndex < 0 || collisionProxy.DataOffset == uint.MaxValue)
            {
                Warn("an entity's collision names a proxy a collision compaction removed - it gets no collision until it is given one again");
                return null;
            }

            Matrix4x4 worldMatrix = entity.CalculateWorldTransformMatrix();
            if (!Matrix4x4.Decompose(worldMatrix, out Vector3 scale, out Quaternion rotation, out Vector3 position))
            {
                position = Vector3.Zero;
                rotation = Quaternion.Identity;
                scale = Vector3.One;
            }

            if (Math.Abs(scale.X) < 1e-6f) scale.X = 1f;
            if (Math.Abs(scale.Y) < 1e-6f) scale.Y = 1f;
            if (Math.Abs(scale.Z) < 1e-6f) scale.Z = 1f;

            float padding = Math.Max(0.25f, Math.Max(Math.Abs(scale.X), Math.Max(Math.Abs(scale.Y), Math.Abs(scale.Z))));

            lock (_havokLock)
            {
                //Prefer world hosts: instance shape = the template compound object itself.
                if (_collision.HasWorldHosts)
                {
                    HavokPackfile.StaticCompoundShape host = _collision.HostFor(mapFlags);
                    HavokPackfile.CompoundInstance instance = EmitCompoundInstance(_collision, host, collisionProxy, mapFlags, position, rotation, scale, padding);

                    HavokPackfile.StaticCompoundShape hostMirror = _collisionMirror?.HostFor(mapFlags);
                    if (hostMirror != null)
                    {
                        HavokPackfile.StaticCompoundShape proxyMirror = _collisionMirror.Packfile.GetCompound(collisionProxy.ProxyIndex);
                        if (proxyMirror != null)
                        {
                            EmitCompoundInstance(_collisionMirror, hostMirror, proxyMirror, mapFlags, position, rotation, scale, padding);
                            if (hostMirror.Instances.Count != host.Instances.Count)
                                throw new InvalidOperationException(
                                    "COLLISION.HKX and HKX64 world-host instance slots diverged during rebuild.");
                        }
                    }
                    return instance;
                }

                //Fallback for packs with no recognisable world host: enqueue onto the template compound.
                int collisionProxyIndex = collisionProxy.ProxyIndex;
                if (!_collision.Prototypes.TryGetValue(collisionProxyIndex, out HavokPackfile.CompoundInstance prototype))
                    return null;

                HavokPackfile.CompoundInstance fallback = _collision.Packfile.EnqueueInstance(collisionProxy, position, rotation, scale, prototype, padding);
                if (_collisionMirror != null && _collisionMirror.Prototypes.TryGetValue(collisionProxyIndex, out HavokPackfile.CompoundInstance prototypeMirror))
                {
                    HavokPackfile.StaticCompoundShape proxyMirror = _collisionMirror.Packfile.GetCompound(collisionProxyIndex);
                    if (proxyMirror != null)
                        _collisionMirror.Packfile.EnqueueInstance(proxyMirror, position, rotation, scale, prototypeMirror, padding);
                }
                return fallback;
            }
        }

        static HavokPackfile.CompoundInstance EmitCompoundInstance(HavokCollisionTarget target, HavokPackfile.StaticCompoundShape host, HavokPackfile.StaticCompoundShape collisionProxy, CollisionMaps.CollisionFlags mapFlags, Vector3 position, Quaternion rotation, Vector3 scale, float padding)
        {
            HavokPackfile.CompoundInstance properties = BuildWorldHostInstanceProperties(collisionProxy.DataOffset, mapFlags, target.FlagsPrototype);
            HavokPackfile.CompoundInstance instance = target.Packfile.EnqueueInstance(host, position, rotation, scale, properties, padding);
            target.Packfile.ExpandDomainWithTransformedChild(host, collisionProxy, position, rotation, scale, padding);
            return instance;
        }

        static HavokPackfile.CompoundInstance BuildWorldHostInstanceProperties(uint templateCompoundDataOffset, CollisionMaps.CollisionFlags mapFlags, HavokPackfile.CompoundInstance flagsPrototype)
        {
            uint filterInfo = (uint)mapFlags & (uint)CollisionMaps.CollisionFlags.COLLISION_TYPE_MASK;
            if ((mapFlags & CollisionMaps.CollisionFlags.GHOSTED) != 0)
                filterInfo = 0x12;

            uint flagBits = 0x3F000006u;
            if (flagsPrototype != null)
            {
                uint proto = BitConverter.ToUInt32(BitConverter.GetBytes(flagsPrototype.Translation.W), 0);
                flagBits = (proto & 0xFFFFFF80u) | 0x6u;
            }

            return new HavokPackfile.CompoundInstance
            {
                Translation = new Vector4(0, 0, 0, BitConverter.ToSingle(BitConverter.GetBytes(flagBits), 0)),
                Rotation = Quaternion.Identity,
                Scale = flagsPrototype != null ? flagsPrototype.Scale : new Vector4(1, 1, 1, BitConverter.ToSingle(BitConverter.GetBytes(0x3F000000u), 0)),
                FilterInfo = filterInfo,
                ChildFilterInfoMask = 0xFFFFFFFFu,
                // note - userdata is populated at the end
                ShapeDataOffset = templateCompoundDataOffset,
                ShapeClassName = "hkpStaticCompoundShape",
            };
        }

        //Adds a box shape to the Havok data (for CollisionBarriers, etc)
        HavokPackfile.CompoundInstance AllocateHavokBoxInstance(InstancedEntity entity, CollisionMaps.CollisionFlags mapFlags)
        {
            if (_collision == null)
                return null;

            HavokPackfile.StaticCompoundShape host = _collision.HostFor(mapFlags);
            if (host == null)
                return null;

            Matrix4x4 worldMatrix = entity.CalculateWorldTransformMatrix();
            if (!Matrix4x4.Decompose(worldMatrix, out Vector3 lossyScale, out Quaternion rotation, out Vector3 position))
            {
                position = Vector3.Zero;
                rotation = Quaternion.Identity;
                lossyScale = Vector3.One;
            }

            Vector3 halfDim = entity.Vectors.Has(ShortGuids.half_dimensions) ? entity.Vectors.Get(ShortGuids.half_dimensions) : new Vector3(0.5f, 1f, 0.5f);
            Vector3 halfExtents = new Vector3(Math.Abs(halfDim.X * lossyScale.X), Math.Abs(halfDim.Y * lossyScale.Y), Math.Abs(halfDim.Z * lossyScale.Z));
            if (halfExtents.X < 1e-4f) halfExtents.X = 1e-4f;
            if (halfExtents.Y < 1e-4f) halfExtents.Y = 1e-4f;
            if (halfExtents.Z < 1e-4f) halfExtents.Z = 1e-4f;

            Vector3 centre = position + Vector3.Transform(new Vector3(0f, halfExtents.Y, 0f), rotation);

            uint filterInfo = (uint)mapFlags & (uint)CollisionMaps.CollisionFlags.COLLISION_TYPE_MASK;
            if ((mapFlags & CollisionMaps.CollisionFlags.GHOSTED) != 0)
                filterInfo = 0x12;

            const uint leafFlagBits = 0x3F000007u;
            Vector3 unityScale = Vector3.One;

            lock (_havokLock)
            {
                HavokPackfile.CompoundInstance instance = EmitBoxInstance(_collision, host, centre, rotation, halfExtents, unityScale, filterInfo, leafFlagBits);

                HavokPackfile.StaticCompoundShape hostMirror = _collisionMirror?.HostFor(mapFlags);
                if (hostMirror != null)
                {
                    EmitBoxInstance(_collisionMirror, hostMirror, centre, rotation, halfExtents, unityScale, filterInfo, leafFlagBits);
                    if (hostMirror.Instances.Count != host.Instances.Count)
                        throw new InvalidOperationException("COLLISION.HKX and HKX64 world-host instance slots diverged during box emit.");
                }

                return instance;
            }
        }

        static HavokPackfile.CompoundInstance EmitBoxInstance(HavokCollisionTarget target, HavokPackfile.StaticCompoundShape host, Vector3 centre, Quaternion rotation, Vector3 halfExtents, Vector3 scale, uint filterInfo, uint leafFlagBits)
        {
            var properties = new HavokPackfile.CompoundInstance
            {
                Translation = new Vector4(0, 0, 0, BitConverter.ToSingle(BitConverter.GetBytes(leafFlagBits), 0)),
                Rotation = Quaternion.Identity,
                Scale = new Vector4(1, 1, 1, BitConverter.ToSingle(BitConverter.GetBytes(0x3F000000u), 0)),
                FilterInfo = filterInfo,
                ChildFilterInfoMask = 0,
                // user data written at the end
                ShapeDataOffset = target.Packfile.AppendBoxShape(halfExtents),
                ShapeClassName = "hkpBoxShape",
            };

            HavokPackfile.CompoundInstance instance = target.Packfile.EnqueueInstance(host, centre, rotation, scale, properties, aabbPadding: 0.05f);
            target.Packfile.ExpandDomainWithBox(host, centre, rotation, halfExtents, scale);
            return instance;
        }

        //This finds every Zone entity and applies itself to any entities connected to it via the 'composites' pin.
        private void CalculateZones()
        {
            ParallelOptions opts = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount };

            Parallel.ForEach(AllEntities, opts, entity =>
            {
                entity.PrimaryZone = ShortGuid.Invalid;
                entity.SecondaryZone = ShortGuid.Invalid;
                entity.PrimaryZoneSourceInstance = ShortGuid.Invalid;
                entity.PrimaryZoneWasDirect = false;
                entity.PrimaryZoneDescentRoot = ShortGuid.Invalid;
            });

            List<InstancedEntity> zones = new List<InstancedEntity>();
            foreach (InstancedEntity entity in AllEntities)
            {
                if (entity.Entity.variant != EntityVariant.FUNCTION)
                    continue;

                FunctionEntity function = (FunctionEntity)entity.Entity;
                if (!function.function.IsFunctionType || function.function.AsFunctionType != FunctionType.Zone)
                    continue;
                if (entity.ThisCompositeInstance == null)
                    continue;

                zones.Add(entity);
            }

            //The zones the level has now, for the zone carry (KeepCarriedZones): a carried pair naming a zone that is gone is stale
            _existingZoneIds = new HashSet<ShortGuid>();
            foreach (InstancedEntity zone in zones)
            {
                ShortGuid id = ResolveZoneId(zone);
                if (id != ShortGuid.Invalid)
                    _existingZoneIds.Add(id);
            }

            //Aliases and proxies of a Zone that carry 'composites' links of their own, which fill the Zone they point at
            _zoneLinkCarriers = FindLinkCarriers(FunctionType.Zone, ShortGuids.composites);

            //SEQUENTIAL on purpose. AssignZone is a first-arrival state machine (first zone to reach an
            //entity becomes primary, later arrivals fight for secondary), so running the zones in
            //Parallel.ForEach made arrival order a thread race - two runs disagreed on ~800 movers, and
            //zone membership flips streaming states, which is visible in-game. Iterating in AllEntities
            //order is deterministic; zones per level number in the dozens, so this costs nothing.
            foreach (InstancedEntity entity in zones)
                ApplyZoneLinks(entity, variablePinsOnly: false);
            foreach (InstancedEntity entity in zones)
                ApplyZoneLinks(entity, variablePinsOnly: true);
        }

        //This finds every EnvironmentMap entity and applies itself to any entities connected to it via the 'Entities' pin
        private void CalculateEnvironmentMaps()
        {
            ParallelOptions opts = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount };

            Parallel.ForEach(AllEntities, opts, entity =>
            {
                entity.EnvironmentMap = null;
            });

            List<(InstancedEntity Entity, Textures.TEX4 Texture, int Priority)> maps = new List<(InstancedEntity, Textures.TEX4, int)>();
            foreach (InstancedEntity entity in AllEntities)
            {
                if (entity.Entity.variant != EntityVariant.FUNCTION)
                    continue;

                FunctionEntity function = (FunctionEntity)entity.Entity;
                if (!function.function.IsFunctionType || function.function.AsFunctionType != FunctionType.EnvironmentMap)
                    continue;
                if (entity.ThisCompositeInstance == null)
                    continue;

                string texturePath = entity.Strings.Get(ShortGuids.Texture);
                if (string.IsNullOrEmpty(texturePath))
                    continue;

                Textures.TEX4 tex = _level.Textures.GetEnvironmentMapByPath(texturePath);
                if (tex == null && _level.Global?.Textures != null)
                    tex = _level.Global.Textures.GetEnvironmentMapByPath(texturePath);
                if (tex == null)
                {
                    Warn("EnvironmentMap texture not found: " + texturePath);
                    continue;
                }

                int priority = entity.Integers.Has(ShortGuids.Priority) ? entity.Integers.Get(ShortGuids.Priority) : 100;
                maps.Add((entity, tex, priority));
            }

            //Where maps overlap the LOWEST Priority value wins: TECH_Comms' priority-80 map over a whole wing gives way to the
            //priority-10 maps of the rooms in it (4,302 retail rows), and every one of the 6,707 rows two or more maps claim
            //over six levels agrees. Stable, so equal priorities keep AllEntities order, as retail does (issue 696).
            maps = maps.OrderBy(m => m.Priority).ToList();

            //Aliases and proxies of an EnvironmentMap that carry 'Entities' links of their own, which the map they point at claims
            _envMapLinkCarriers = FindLinkCarriers(FunctionType.EnvironmentMap, ShortGuids.Entities);

            foreach (var map in maps)
                ApplyEnvironmentMapLinks(map.Entity, map.Texture, variablePinsOnly: false);
            foreach (var map in maps)
                ApplyEnvironmentMapLinks(map.Entity, map.Texture, variablePinsOnly: true);
        }

        private void ApplyEnvironmentMapLinks(InstancedEntity entity, Textures.TEX4 texture, bool variablePinsOnly)
        {
            ApplyEnvironmentMapLinksOf(entity, texture, variablePinsOnly);

            //As for zones, 'Entities' links on an alias (or proxy) of this map are the map's own, read where they are written:
            //TECH_RnD_HzdLab's eight reach 1,629 drawn instances retail writes a row for, and every row is the map they point at
            if (_envMapLinkCarriers != null && _envMapLinkCarriers.TryGetValue(entity, out List<InstancedEntity> carriers))
            {
                foreach (InstancedEntity carrier in carriers)
                    ApplyEnvironmentMapLinksOf(carrier, texture, variablePinsOnly);
            }
        }

        //Aliases and proxies of an EnvironmentMap that carry 'Entities' links, by the map instance they point at (CalculateEnvironmentMaps)
        private Dictionary<InstancedEntity, List<InstancedEntity>> _envMapLinkCarriers;

        //The 'Entities' links on one entity - the EnvironmentMap, or an alias or proxy of it - applied with the map's texture
        private void ApplyEnvironmentMapLinksOf(InstancedEntity holder, Textures.TEX4 texture, bool variablePinsOnly)
        {
            Dictionary<ShortGuid, InstancedEntity> siblings = null;
            InstancedEntity FindSibling(ShortGuid id)
            {
                if (siblings == null)
                {
                    List<InstancedEntity> list = holder.ThisCompositeInstance.Entities;
                    siblings = new Dictionary<ShortGuid, InstancedEntity>(list.Count);
                    foreach (InstancedEntity sibling in list)
                        siblings[sibling.Entity.shortGUID] = sibling;
                }
                siblings.TryGetValue(id, out InstancedEntity found);
                return found;
            }

            foreach (EntityConnector link in holder.Entity.childLinks)
            {
                if (link.thisParamID != ShortGuids.Entities)
                    continue;

                InstancedEntity linkedEnt = FindSibling(link.linkedEntityID);
                if (linkedEnt?.Entity == null)
                    continue;

                bool isVariable = linkedEnt.Entity is VariableEntity;
                if (variablePinsOnly != isVariable)
                    continue;

                if (linkedEnt.Entity is TriggerSequence trig)
                {
                    foreach (TriggerSequence.SequenceEntry entry in trig.sequence)
                    {
                        InstancedEntity target = FollowPointer(ResolvePathInComposite(holder.ThisCompositeInstance, entry.connectedEntity));
                        if (target == null)
                            continue;

                        AssignEnvironmentMap(target, texture);
                        AssignEnvironmentMapIntoChildComposite(target, texture, descendIntoShared: false);
                    }
                }
                else if (linkedEnt.Entity is VariableEntity varEnt)
                {
                    InstancedEntity hostPlacement = holder.ParentCompositeInstanceEntity;
                    InstancedComposite parentInst = holder.ParentCompositeInstance;
                    if (hostPlacement?.Entity == null || parentInst?.Entities == null)
                        continue;

                    ShortGuid pinName = varEnt.name;
                    ShortGuid pinGuid = varEnt.shortGUID;

                    foreach (EntityConnector plink in hostPlacement.Entity.childLinks)
                    {
                        if (plink.thisParamID != pinName && plink.thisParamID != pinGuid)
                            continue;

                        InstancedEntity target = null;
                        foreach (InstancedEntity sibling in parentInst.Entities)
                        {
                            if (sibling.Entity != null && sibling.Entity.shortGUID == plink.linkedEntityID)
                            {
                                target = sibling;
                                break;
                            }
                        }
                        target = FollowPointer(target);
                        if (target == null)
                            continue;

                        AssignEnvironmentMap(target, texture);
                        AssignEnvironmentMapIntoChildComposite(target, texture, descendIntoShared: true);
                    }
                }
                else
                {
                    InstancedEntity target = FollowPointer(linkedEnt);
                    AssignEnvironmentMap(target, texture);
                    AssignEnvironmentMapIntoChildComposite(target, texture, descendIntoShared: false);
                }
            }
        }

        private static void AssignEnvironmentMapIntoChildComposite(InstancedEntity entity, Textures.TEX4 texture, bool descendIntoShared = false)
        {
            if (entity?.ChildCompositeInstance == null)
                return;
            if (!descendIntoShared && entity.Bools.Get(ShortGuids.is_shared))
                return;
            AssignEnvironmentMap(entity.ChildCompositeInstance, texture, descendIntoShared);
        }

        private static void AssignEnvironmentMap(InstancedComposite composite, Textures.TEX4 texture, bool descendIntoShared = false)
        {
            if (composite?.Entities == null)
                return;

            foreach (InstancedEntity entity in composite.Entities)
            {
                AssignEnvironmentMap(entity, texture);
                if (entity?.ChildCompositeInstance == null)
                    continue;
                if (!descendIntoShared && entity.Bools.Get(ShortGuids.is_shared))
                    continue;
                AssignEnvironmentMap(entity.ChildCompositeInstance, texture, descendIntoShared);
            }
        }

        private static void AssignEnvironmentMap(InstancedEntity entity, Textures.TEX4 texture)
        {
            if (entity == null || texture == null)
                return;

            //Only apply to some types (todo - is this correct?)
            if (entity.Entity is FunctionEntity fe &&
                fe.function.IsFunctionType &&
                fe.function.AsFunctionType != FunctionType.ModelReference &&
                fe.function.AsFunctionType != FunctionType.SurfaceEffectBox &&
                fe.function.AsFunctionType != FunctionType.SurfaceEffectSphere)
                return;

            lock (entity)
            {
                if (entity.EnvironmentMap != null)
                    return;
                entity.EnvironmentMap = texture;
            }
        }

        private void ApplyZoneLinks(InstancedEntity entity, bool variablePinsOnly)
        {
            ShortGuid zoneId = ResolveZoneId(entity);
            if (zoneId == ShortGuid.Invalid)
                return;

            ShortGuid zoneSourceInstance = entity.ThisCompositeInstance.InstanceID;
            ApplyZoneLinksOf(entity, zoneId, zoneSourceInstance, variablePinsOnly);

            //CATHODE adds an alias's links to the entity it points at, so 'composites' links on an alias (or proxy) of this
            //Zone fill it too - read where they are written, in the alias's own composite instance
            if (_zoneLinkCarriers != null && _zoneLinkCarriers.TryGetValue(entity, out List<InstancedEntity> carriers))
            {
                foreach (InstancedEntity carrier in carriers)
                    ApplyZoneLinksOf(carrier, zoneId, zoneSourceInstance, variablePinsOnly);
            }
        }

        //Aliases and proxies of a Zone that carry 'composites' links, by the Zone instance they point at (CalculateZones)
        private Dictionary<InstancedEntity, List<InstancedEntity>> _zoneLinkCarriers;

        //The zone ids of the level's Zone entities as this build found them (CalculateZones)
        private HashSet<ShortGuid> _existingZoneIds;

        //The zone ids the level's movers and collision rows were in on disk, before this build (SnapshotModelParams)
        private HashSet<ShortGuid> _diskZoneIds;

        /// <summary>
        /// Whether the zone pair a mover or collision row had on disk should replace the one this build computed. The carry keeps
        /// retail's per-entity choices, which our pass does not reproduce: the order of a contested pair, the global zone retail
        /// gives Required_Assets spawn templates and many fog spheres, and the zone of content our pass files under another
        /// (on 7 Nov 2026, a carry that yielded whenever the zones disagreed moved 245-360 retail movers a campaign level and
        /// 1,701 on SALVAGEMODE1). But a carry that always stands kept every zone edit from reaching content built before: content
        /// first built unzoned stayed in the global zone whatever zones were added later (a level made in the editor, zoned
        /// afterwards, streamed nothing). So the computed pair is taken where the zones changed since the level was last built:
        /// the carried pair names a zone the level no longer has (it was deleted), or the computed pair names a zone that nothing
        /// on disk is in (it was added) and the content was unzoned or has left its old zone. Content that keeps its old zone and
        /// also gains an unused one keeps what was built: on disk that looks exactly like retail's own empty zones that our pass
        /// fills (ENVIRONMENT_HospitalLower's Zone_1, beside ZONE_AmbulanceBay, takes the Required_Assets hacking tool on
        /// SCI_HOSPITALLOWER and SCI_ANDROIDLAB). So sharing content with a new zone (create_zone's default on_claimed 'share')
        /// does not move it; taking it ('move') does. Otherwise what was built stands - all 36 shipped levels re-instance to
        /// retail's zones (7 Nov 2026). Moving content between two zones that both existed at the last build is not seen here
        /// either (the carried pair stands).
        /// </summary>
        private bool KeepCarriedZones(ShortGuid carriedPrimary, ShortGuid carriedSecondary, ShortGuid computedPrimary, ShortGuid computedSecondary)
        {
            bool Real(ShortGuid z) => z != ShortGuid.Invalid && z != GlobalZoneId;
            if (_existingZoneIds != null && ((Real(carriedPrimary) && !_existingZoneIds.Contains(carriedPrimary)) ||
                                             (Real(carriedSecondary) && !_existingZoneIds.Contains(carriedSecondary))))
                return false;
            bool Added(ShortGuid z) => Real(z) && z != carriedPrimary && z != carriedSecondary && _diskZoneIds != null && !_diskZoneIds.Contains(z);
            if (!Added(computedPrimary) && !Added(computedSecondary))
                return true;
            bool keepsOld = (Real(carriedPrimary) && (carriedPrimary == computedPrimary || carriedPrimary == computedSecondary)) ||
                            (Real(carriedSecondary) && (carriedSecondary == computedPrimary || carriedSecondary == computedSecondary));
            return keepsOld;
        }

        //The 'composites' links on one entity - the Zone, or an alias or proxy of it - applied to the zone
        private void ApplyZoneLinksOf(InstancedEntity holder, ShortGuid zoneId, ShortGuid zoneSourceInstance, bool variablePinsOnly)
        {
            Dictionary<ShortGuid, InstancedEntity> siblings = null;
            InstancedEntity FindSibling(ShortGuid id)
            {
                if (siblings == null)
                {
                    List<InstancedEntity> list = holder.ThisCompositeInstance.Entities;
                    siblings = new Dictionary<ShortGuid, InstancedEntity>(list.Count);
                    foreach (InstancedEntity sibling in list)
                        siblings[sibling.Entity.shortGUID] = sibling;
                }
                siblings.TryGetValue(id, out InstancedEntity found);
                return found;
            }

            foreach (EntityConnector link in holder.Entity.childLinks)
            {
                if (link.thisParamID != ShortGuids.composites)
                    continue;

                InstancedEntity linkedEnt = FindSibling(link.linkedEntityID);
                if (linkedEnt?.Entity == null)
                    continue;

                bool isVariable = linkedEnt.Entity is VariableEntity;
                if (variablePinsOnly != isVariable)
                    continue;

                if (linkedEnt.Entity is TriggerSequence trig)
                {
                    foreach (TriggerSequence.SequenceEntry entry in trig.sequence)
                    {
                        InstancedEntity target = FollowPointer(ResolvePathInComposite(holder.ThisCompositeInstance, entry.connectedEntity));
                        if (target == null)
                            continue;

                        AssignZone(target, zoneId, zoneSourceInstance, isDirect: true, descentRoot: ShortGuid.Invalid);
                        AssignZoneIntoChildComposite(target, zoneId, zoneSourceInstance, descendIntoShared: false);
                    }
                }
                else if (linkedEnt.Entity is VariableEntity varEnt)
                {
                    InstancedEntity hostPlacement = holder.ParentCompositeInstanceEntity;
                    InstancedComposite parentInst = holder.ParentCompositeInstance;
                    if (hostPlacement?.Entity == null || parentInst?.Entities == null)
                        continue;

                    ShortGuid pinName = varEnt.name;
                    ShortGuid pinGuid = varEnt.shortGUID;

                    foreach (EntityConnector plink in hostPlacement.Entity.childLinks)
                    {
                        if (plink.thisParamID != pinName && plink.thisParamID != pinGuid)
                            continue;

                        InstancedEntity target = null;
                        foreach (InstancedEntity sibling in parentInst.Entities)
                        {
                            if (sibling.Entity != null && sibling.Entity.shortGUID == plink.linkedEntityID)
                            {
                                target = sibling;
                                break;
                            }
                        }
                        target = FollowPointer(target);
                        if (target == null)
                            continue;

                        AssignZoneIfUnzoned(target, zoneId, zoneSourceInstance);
                        AssignZoneIntoChildCompositeIfUnzoned(target, zoneId, zoneSourceInstance, descendIntoShared: true);
                    }
                }
                else
                {
                    InstancedEntity target = FollowPointer(linkedEnt);
                    AssignZone(target, zoneId, zoneSourceInstance, isDirect: true, descentRoot: ShortGuid.Invalid);
                    AssignZoneIntoChildComposite(target, zoneId, zoneSourceInstance, descendIntoShared: false);
                }
            }
        }

        //Aliases and proxies of a 'type' entity carrying 'param' links of their own, by the instance they point at: CATHODE adds
        //an alias's links to the entity it points at, so those are that entity's links too
        private Dictionary<InstancedEntity, List<InstancedEntity>> FindLinkCarriers(FunctionType type, ShortGuid param)
        {
            Dictionary<InstancedEntity, List<InstancedEntity>> carriersOf = new Dictionary<InstancedEntity, List<InstancedEntity>>();
            foreach (InstancedEntity entity in AllEntities)
            {
                if (!(entity.Entity is AliasEntity || entity.Entity is ProxyEntity) || entity.ThisCompositeInstance == null)
                    continue;
                if (!entity.Entity.childLinks.Any(link => link.thisParamID == param))
                    continue;

                InstancedEntity target = FollowPointer(entity);
                if (target == entity || target.ThisCompositeInstance == null || !(target.Entity is FunctionEntity function)
                    || !function.function.IsFunctionType || function.function.AsFunctionType != type)
                    continue;

                if (!carriersOf.TryGetValue(target, out List<InstancedEntity> carriers))
                {
                    carriers = new List<InstancedEntity>();
                    carriersOf[target] = carriers;
                }
                carriers.Add(entity);
            }
            return carriersOf;
        }

        /* An alias or proxy stands in for the entity it names, and that entity is what a zone holds: retail's movers for an
           alias's target carry the zone the alias is listed in (HAB_Airport: 132 of 132 over 26 Zone.composites links to
           aliases), and the alias itself draws nothing. An EnvironmentMap claims the same way. Followed as they are applied -
           an alias's path from its own composite instance, a proxy's from the level root - and handed back unchanged when it
           is neither or names nothing here. */
        private InstancedEntity FollowPointer(InstancedEntity entity)
        {
            InstancedEntity current = entity;
            for (int hop = 0; hop < 8 && current != null; hop++)
            {
                InstancedEntity next;
                if (current.Entity is AliasEntity alias)
                    next = ResolvePathInComposite(current.ThisCompositeInstance, alias.alias);
                else if (current.Entity is ProxyEntity proxy)
                    next = ResolveProxyInstance(proxy);
                else
                    return current;
                if (next == null)
                    return current;
                current = next;
            }
            return current;
        }

        //A proxy's path names the instance from the level root (its first step is a composite id; a step written twice in a
        //row is one step, as CommandsUtils.ResolveProxy reads it)
        private InstancedEntity ResolveProxyInstance(ProxyEntity proxy)
        {
            ShortGuid[] hierarchy = proxy?.proxy?.path;
            if (Root == null || hierarchy == null || hierarchy.Length <= 2)
                return null;

            List<ShortGuid> steps = new List<ShortGuid>(hierarchy.Length);
            for (int i = 1; i < hierarchy.Length; i++)
            {
                if (hierarchy[i] == ShortGuid.Invalid || hierarchy[i] == hierarchy[i - 1])
                    continue;
                steps.Add(hierarchy[i]);
            }
            return steps.Count == 0 ? null : ResolvePathInComposite(Root, new EntityPath(steps.ToArray()));
        }

        private static ShortGuid ResolveZoneId(InstancedEntity zoneEntity)
        {
            if (zoneEntity?.Entity == null || zoneEntity.ThisCompositeInstance == null)
                return ShortGuid.Invalid;
            uint instance = zoneEntity.ThisCompositeInstance.InstanceID.AsUInt32;
            uint entityId = zoneEntity.Entity.shortGUID.AsUInt32;
            if (instance == 0 && entityId == 0)
                return ShortGuid.Invalid;
            return new ShortGuid(instance + entityId + 1);
        }

        private static void AssignZoneIntoChildComposite(InstancedEntity entity, ShortGuid zoneId, ShortGuid zoneSourceInstance, bool descendIntoShared = false)
        {
            if (entity?.ChildCompositeInstance == null)
                return;
            if (!descendIntoShared && entity.Bools.Get(ShortGuids.is_shared))
                return;
            ShortGuid descentRoot = entity.ChildCompositeInstance.InstanceID;
            AssignZone(entity.ChildCompositeInstance, zoneId, zoneSourceInstance, descentRoot, descendIntoShared);
        }

        private static void AssignZoneIntoChildCompositeIfUnzoned(InstancedEntity entity, ShortGuid zoneId, ShortGuid zoneSourceInstance, bool descendIntoShared = true)
        {
            if (entity?.ChildCompositeInstance == null)
                return;
            if (!descendIntoShared && entity.Bools.Get(ShortGuids.is_shared))
                return;
            AssignZoneIfUnzoned(entity.ChildCompositeInstance, zoneId, zoneSourceInstance, descendIntoShared);
        }

        private static void AssignZone(InstancedComposite composite, ShortGuid zoneId, ShortGuid zoneSourceInstance, ShortGuid descentRoot, bool descendIntoShared = false)
        {
            if (composite?.Entities == null)
                return;

            foreach (InstancedEntity entity in composite.Entities)
            {
                AssignZone(entity, zoneId, zoneSourceInstance, isDirect: false, descentRoot: descentRoot);
                if (entity?.ChildCompositeInstance == null)
                    continue;
                if (!descendIntoShared && entity.Bools.Get(ShortGuids.is_shared))
                    continue;
                AssignZone(entity.ChildCompositeInstance, zoneId, zoneSourceInstance, descentRoot, descendIntoShared);
            }
        }

        private static void AssignZoneIfUnzoned(InstancedComposite composite, ShortGuid zoneId, ShortGuid zoneSourceInstance, bool descendIntoShared = true)
        {
            if (composite?.Entities == null)
                return;

            foreach (InstancedEntity entity in composite.Entities)
            {
                AssignZoneIfUnzoned(entity, zoneId, zoneSourceInstance);
                AssignZoneIntoChildCompositeIfUnzoned(entity, zoneId, zoneSourceInstance, descendIntoShared);
            }
        }

        private static void AssignZone(InstancedEntity entity, ShortGuid zoneId, ShortGuid zoneSourceInstance, bool isDirect, ShortGuid descentRoot)
        {
            //The logic here is a result of a lot of trial and error. I'm not sure it's correct really given its so convoluted, but it seems to hold up.

            if (entity == null || zoneId == ShortGuid.Invalid)
                return;

            lock (entity)
            {
                if (entity.PrimaryZone == zoneId || entity.SecondaryZone == zoneId)
                    return;

                if (entity.PrimaryZone == ShortGuid.Invalid)
                {
                    entity.PrimaryZone = zoneId;
                    entity.PrimaryZoneSourceInstance = zoneSourceInstance;
                    entity.PrimaryZoneWasDirect = isDirect;
                    entity.PrimaryZoneDescentRoot = isDirect ? ShortGuid.Invalid : descentRoot;
                    return;
                }

                if (!isDirect && !entity.PrimaryZoneWasDirect && descentRoot != ShortGuid.Invalid && entity.PrimaryZoneDescentRoot != ShortGuid.Invalid && descentRoot != entity.PrimaryZoneDescentRoot)
                {
                    if (IsCloserDescentRoot(entity, descentRoot, entity.PrimaryZoneDescentRoot))
                    {
                        entity.PrimaryZone = zoneId;
                        entity.PrimaryZoneSourceInstance = zoneSourceInstance;
                        entity.PrimaryZoneWasDirect = false;
                        entity.PrimaryZoneDescentRoot = descentRoot;
                        entity.SecondaryZone = ShortGuid.Invalid;
                        return;
                    }
                    if (IsCloserDescentRoot(entity, entity.PrimaryZoneDescentRoot, descentRoot))
                        return;
                }

                if (isDirect && !entity.PrimaryZoneWasDirect)
                {
                    ShortGuid demotedRoot = entity.PrimaryZoneDescentRoot;
                    if (entity.SecondaryZone == ShortGuid.Invalid && IsPeerPackageDescentRoot(entity, demotedRoot))
                    {
                        entity.SecondaryZone = zoneId;
                        return;
                    }

                    entity.PrimaryZone = zoneId;
                    entity.PrimaryZoneSourceInstance = zoneSourceInstance;
                    entity.PrimaryZoneWasDirect = true;
                    entity.PrimaryZoneDescentRoot = ShortGuid.Invalid;
                    entity.SecondaryZone = ShortGuid.Invalid;
                    return;
                }

                if (entity.SecondaryZone != ShortGuid.Invalid)
                {
                    if (isDirect && entity.PrimaryZoneWasDirect)
                        Console.WriteLine("WARNING: an entity tried to apply itself to more than two zones");
                    return;
                }

                bool bothDirect = isDirect && entity.PrimaryZoneWasDirect;
                bool bothDescentSameRoot = !isDirect && !entity.PrimaryZoneWasDirect && descentRoot != ShortGuid.Invalid && descentRoot == entity.PrimaryZoneDescentRoot && zoneSourceInstance != entity.PrimaryZoneSourceInstance;
                bool descentOntoDirect = !isDirect && entity.PrimaryZoneWasDirect && IsPeerPackageDescentRoot(entity, descentRoot);
                bool siblingZoneSources = zoneSourceInstance != ShortGuid.Invalid && zoneSourceInstance == entity.PrimaryZoneSourceInstance && !(entity.PrimaryZoneWasDirect && !isDirect && !IsPeerPackageDescentRoot(entity, descentRoot));

                if (bothDirect || bothDescentSameRoot || descentOntoDirect || siblingZoneSources)
                    entity.SecondaryZone = zoneId;
            }
        }

        private static bool IsPeerPackageDescentRoot(InstancedEntity entity, ShortGuid descentRoot)
        {
            if (entity == null || descentRoot == ShortGuid.Invalid)
                return false;

            InstancedEntity walk = entity;
            for (int hop = 0; walk != null && hop < 3; hop++)
            {
                if (walk.ThisCompositeInstance != null &&
                    walk.ThisCompositeInstance.InstanceID == descentRoot)
                    return true;
                if (walk.ParentCompositeInstanceEntity?.ChildCompositeInstance != null &&
                    walk.ParentCompositeInstanceEntity.ChildCompositeInstance.InstanceID == descentRoot)
                    return true;
                walk = walk.ParentCompositeInstanceEntity;
            }
            return false;
        }

        private static bool IsCloserDescentRoot(InstancedEntity entity, ShortGuid candidateRoot, ShortGuid incumbentRoot)
        {
            if (entity == null || candidateRoot == ShortGuid.Invalid || incumbentRoot == ShortGuid.Invalid)
                return false;
            if (candidateRoot == incumbentRoot)
                return false;

            InstancedEntity walkEnt = entity;
            for (int guard = 0; walkEnt != null && guard < 64; guard++)
            {
                InstancedComposite comp = walkEnt.ThisCompositeInstance;
                if (comp != null)
                {
                    if (comp.InstanceID == candidateRoot)
                        return true;
                    if (comp.InstanceID == incumbentRoot)
                        return false;
                }
                walkEnt = walkEnt.ParentCompositeInstanceEntity;
            }
            return false;
        }

        private static void AssignZoneIfUnzoned(InstancedEntity entity, ShortGuid zoneId, ShortGuid zoneSourceInstance)
        {
            if (entity == null || zoneId == ShortGuid.Invalid)
                return;

            lock (entity)
            {
                if (entity.PrimaryZone != ShortGuid.Invalid)
                    return;
                entity.PrimaryZone = zoneId;
                entity.PrimaryZoneSourceInstance = zoneSourceInstance;
                entity.PrimaryZoneWasDirect = false;
                entity.PrimaryZoneDescentRoot = ShortGuid.Invalid;
            }
        }

        //Composite instance -> its entities by GUID, while zones and environment maps are resolved (null otherwise). Keyed by
        //reference, as InstancedComposite compares by InstanceID. A null value means visited once: indexed on the second visit.
        private Dictionary<object, Dictionary<ShortGuid, InstancedEntity>> _pathIndex;
        private static readonly Dictionary<ShortGuid, InstancedEntity> PathIndexUnusable = new Dictionary<ShortGuid, InstancedEntity>();

        //The first entity of the instance with that GUID, as a scan of its Entities in order finds it
        private InstancedEntity FirstEntityWithGuid(InstancedComposite composite, ShortGuid id)
        {
            Dictionary<ShortGuid, InstancedEntity> byId = null;
            if (_pathIndex != null)
            {
                if (!_pathIndex.TryGetValue(composite, out byId))
                    _pathIndex.Add(composite, null);
                else if (byId == null)
                {
                    byId = new Dictionary<ShortGuid, InstancedEntity>(composite.Entities.Count);
                    foreach (InstancedEntity e in composite.Entities)
                    {
                        //The scan would throw on reaching this one, so an instance holding it keeps the scan
                        if (e?.Entity == null) { byId = PathIndexUnusable; break; }
                        if (!byId.ContainsKey(e.Entity.shortGUID))
                            byId.Add(e.Entity.shortGUID, e);
                    }
                    _pathIndex[composite] = byId;
                }
            }
            if (byId != null && !ReferenceEquals(byId, PathIndexUnusable))
                return byId.TryGetValue(id, out InstancedEntity found) ? found : null;

            foreach (InstancedEntity e in composite.Entities)
                if (e.Entity.shortGUID == id)
                    return e;
            return null;
        }

        //Look up an entity in the current composite instance by following the path
        private InstancedEntity ResolvePathInComposite(InstancedComposite start, EntityPath path)
        {
            if (start?.Entities == null || path?.path == null || path.path.Length == 0)
                return null;

            InstancedComposite current = start;
            InstancedEntity last = null;
            int lastIndex = path.path.Length - 1;
            if (lastIndex >= 0 && path.path[lastIndex] == ShortGuid.Invalid)
                lastIndex--;

            for (int i = 0; i <= lastIndex; i++)
            {
                ShortGuid step = path.path[i];
                if (step == ShortGuid.Invalid || current?.Entities == null)
                    return null;

                InstancedEntity next = FirstEntityWithGuid(current, step);
                if (next == null)
                    return null;

                last = next;
                if (i < lastIndex)
                {
                    if (next.ChildCompositeInstance == null)
                        return null;
                    current = next.ChildCompositeInstance;
                }
            }
            return last;
        }

        //Pristine MODEL_PARAMS per resource GUID, harvested before the mover list is discarded
        //and written back once the rebuilt movers exist. Environment renderable types only: a
        //LIGHT's first 16 constant bytes are DEFERRED_PARAMS and must never be touched.
        private System.Collections.Generic.Dictionary<ulong, byte[]> _retailModelParams = null;
        private System.Collections.Generic.Dictionary<ulong, byte[][]> _retailFxConstants = null;
        private System.Collections.Generic.Dictionary<ulong, bool> _retailRequiresScript = null;
        private System.Collections.Generic.Dictionary<ulong, (byte[] refs, int index)> _retailRuntimeRefs = null;
        private System.Collections.Generic.Dictionary<ulong, (ShortGuid primary, ShortGuid secondary)> _retailZones = null;
        private System.Collections.Generic.Dictionary<(uint inst, uint ent, uint res), (ShortGuid zone, CollisionMaps.CollisionFlags flags)> _retailCollisionZones = null;
        private System.Collections.Generic.Dictionary<ulong, int> _retailResourceIndex = null;

        private void SnapshotModelParams()
        {
            _retailModelParams = new System.Collections.Generic.Dictionary<ulong, byte[]>();
            _retailFxConstants = new System.Collections.Generic.Dictionary<ulong, byte[][]>();
            _retailRequiresScript = new System.Collections.Generic.Dictionary<ulong, bool>();
            _retailRuntimeRefs = new System.Collections.Generic.Dictionary<ulong, (byte[], int)>();
            _retailZones = new System.Collections.Generic.Dictionary<ulong, (ShortGuid, ShortGuid)>();

            // RESOURCES.BIN index assignment: a row's index is just its position in the runtime list, and
            // the rebuild hands out positions in instancing order, so almost every pair lands at an index
            // retail did not use. The engine resolves entities through this table at spawn, so retail's
            // assignment is restored before save.
            _retailResourceIndex = new System.Collections.Generic.Dictionary<ulong, int>();
            if (_level.Resources?.Entries != null)
                for (int ri = 0; ri < _level.Resources.Entries.Count; ri++)
                {
                    Resources.Resource r = _level.Resources.Entries[ri];
                    if (r == null) continue;
                    ulong rkey = ((ulong)r.composite_instance_id.AsUInt32 << 32) | r.resource_id.AsUInt32;
                    if (!_retailResourceIndex.ContainsKey(rkey))
                        _retailResourceIndex[rkey] = ri;
                }

            // Collision-row zones and flags: COLLISION.MAP feeds the engine's position->zone lookup and
            // collider state. Its rows take the same computed PrimaryZone the movers do plus the
            // ShouldApplyFrozen best-guess for the state bits, and both differ from retail, so retail's
            // own answer is carried per row.
            _retailCollisionZones = new System.Collections.Generic.Dictionary<(uint, uint, uint), (ShortGuid, CollisionMaps.CollisionFlags)>();
            // Every zone something on disk is in (KeepCarriedZones: a zone nothing is in was added since the last build)
            _diskZoneIds = new HashSet<ShortGuid>();
            foreach (Movers.MOVER_DESCRIPTOR m in _level.Movers.Entries)
            {
                if (m == null) continue;
                _diskZoneIds.Add(m.PrimaryZoneID);
                _diskZoneIds.Add(m.SecondaryZoneID);
            }
            if (_level.CollisionMaps?.Entries != null)
                foreach (CollisionMaps.COLLISION_MAPPING row in _level.CollisionMaps.Entries)
                    if (row != null)
                        _diskZoneIds.Add(row.ZoneID);
            if (_level.CollisionMaps?.Entries != null)
                foreach (CollisionMaps.COLLISION_MAPPING row in _level.CollisionMaps.Entries)
                {
                    if (row?.Entity == null)
                        continue;
                    var ckey = (row.Entity.composite_instance_id.AsUInt32, row.Entity.entity_id.AsUInt32, row.ResourceGUID.AsUInt32);
                    if (!_retailCollisionZones.ContainsKey(ckey))
                        _retailCollisionZones[ckey] = (row.ZoneID, row.Flags);
                }
            foreach (Movers.MOVER_DESCRIPTOR m in _level.Movers.Entries)
            {
                if (m.Resource == null || m.RenderableElements == null || m.RenderableElements.Count == 0)
                    continue;
                RenderableInstanceType type;
                try { type = m.GetRenderableType(); }
                catch { continue; }
                ulong key = ((ulong)m.Resource.composite_instance_id.AsUInt32 << 32) | m.Resource.resource_id.AsUInt32;

                // RequiresScript: the rule is undecoded (hardcoding either way disagrees with a
                // third of retail). Retail's own answer is carried per mover.
                if (m.Flags != null && !_retailRequiresScript.ContainsKey(key))
                    _retailRequiresScript[key] = m.Flags.RequiresScript;

                // The runtime words (RuntimeRefs at +256, RuntimeIndex at +280): retail fills the
                // refs on EVERY mover and hands ~40% a unique sequential RuntimeIndex; we used to zero
                // one and write a bogus mover index for the other. RuntimeIndex is the mover's row in
                // ENVIRONMENTMAP.BIN, and Movers renumbers it from the rows it writes - carrying it only
                // decides which movers keep a row.
                if (!_retailRuntimeRefs.ContainsKey(key))
                    _retailRuntimeRefs[key] = (m.RuntimeRefs, m.RuntimeIndex);

                // Zones: our AssignZone pass disagrees with retail's per-entity arrival order on up to
                // 38% of a level's movers - retail resolves the same contested zone PAIR both ways
                // depending on the entity, so the true rule is per-entity and still undecoded. Zone
                // membership drives streaming. Retail's own pair is carried per mover; the computed pass
                // still covers new content.
                if (!_retailZones.ContainsKey(key))
                    _retailZones[key] = (m.PrimaryZoneID, m.SecondaryZoneID);

                // FX movers: the whole constant pair is carried verbatim. Retail's fogsphere GPU block is
                // NOT the authored-parameter layout our generation writes, and the mismatch rendered
                // vented-gas floor fog invisible. Until that layout is decoded, retail's bytes are
                // strictly better for every unedited FX entity.
                if (type == RenderableInstanceType.FOGSPHERE ||
                    type == RenderableInstanceType.DYNAMICFX ||
                    type == RenderableInstanceType.DYNAMICFX_UNIQUE_MAT)
                {
                    if (!_retailFxConstants.ContainsKey(key))
                        _retailFxConstants[key] = new byte[][]
                        {
                            m.GPUConstants?.RawBytes,
                            m.RenderConstants?.RawBytes
                        };
                    continue;
                }

                if (type != RenderableInstanceType.ENVIRONMENT &&
                    type != RenderableInstanceType.ENVIRONMENT_EXTRA &&
                    type != RenderableInstanceType.MISC)
                    continue;
                byte[] raw = m.RenderConstants?.RawBytes;
                if (raw == null || raw.Length < 16)
                    continue;
                if (_retailModelParams.ContainsKey(key))
                    continue;
                byte[] copy = new byte[16];
                Array.Copy(raw, copy, 16);
                _retailModelParams[key] = copy;
            }
        }

        //Pristine MODEL_PARAMS (first 16 bytes of RENDER_CONSTANTS) per resource GUID for the
        //radiosity patch census, taken from the LOADED movers before instancing mutates them.
        //Environment renderable types only - a LIGHT's first 16 constant bytes are
        //DEFERRED_PARAMS and must never be treated as a lightmap rect.
        private static System.Collections.Generic.Dictionary<ulong, byte[]> HarvestPristineModelParams(Level level)
        {
            var result = new System.Collections.Generic.Dictionary<ulong, byte[]>();
            foreach (Movers.MOVER_DESCRIPTOR m in level.Movers.Entries)
            {
                if (m.Resource == null || m.RenderableElements == null || m.RenderableElements.Count == 0)
                    continue;
                RenderableInstanceType type;
                try { type = m.GetRenderableType(); }
                catch { continue; }
                if (type != RenderableInstanceType.ENVIRONMENT &&
                    type != RenderableInstanceType.ENVIRONMENT_EXTRA &&
                    type != RenderableInstanceType.MISC)
                    continue;
                byte[] raw = m.RenderConstants?.RawBytes;
                if (raw == null || raw.Length < 16)
                    continue;
                ulong key = ((ulong)m.Resource.composite_instance_id.AsUInt32 << 32) | m.Resource.resource_id.AsUInt32;
                if (result.ContainsKey(key))
                    continue;
                byte[] copy = new byte[16];
                Array.Copy(raw, copy, 16);
                result[key] = copy;
            }
            return result;
        }

        private void ApplyAlphaLightConstants()
        {
            int written = 0;
            foreach (InstancedEntity entity in AllEntities)
            {
                Movers.MOVER_DESCRIPTOR mover = entity.Mover;
                if (mover?.RenderConstants == null || mover.RenderableElements == null || mover.RenderableElements.Count == 0)
                    continue;
                if (!(entity.Entity is FunctionEntity function) || function.function.AsFunctionType != FunctionType.ModelReference)
                    continue;
                if (!(function.GetParameter(ShortGuids.alpha_light_offset_x)?.content is cFloat offsetX))
                    continue;
                if (!AlphalightBaker.UsesAlphaLighting(mover.RenderableElements[0].Material))
                    continue;

                Vector3 normal = (function.GetParameter(ShortGuids.alpha_light_average_normal)?.content as cVector3)?.value ?? Vector3.Zero;
                float[] values =
                {
                    offsetX.value,
                    (function.GetParameter(ShortGuids.alpha_light_offset_y)?.content as cFloat)?.value ?? 0.0f,
                    (function.GetParameter(ShortGuids.alpha_light_scale_x)?.content as cFloat)?.value ?? 0.0f,
                    (function.GetParameter(ShortGuids.alpha_light_scale_y)?.content as cFloat)?.value ?? 0.0f,
                    normal.X, normal.Y, normal.Z
                };
                byte[] raw = mover.RenderConstants.RawBytes;
                for (int i = 0; i < values.Length; i++)
                    Array.Copy(BitConverter.GetBytes(values[i]), 0, raw, 16 + i * 4, 4);
                mover.RenderConstants.SetRawBytes(raw);
                written++;
            }
            if (written > 0)
                Console.WriteLine("Instancing: wrote alphalight atlas boxes for " + written + " movers");
        }

        private void CarryRetailModelParams()
        {
            if (_retailModelParams == null || _retailModelParams.Count == 0)
                return;
            int carried = 0;
            foreach (Movers.MOVER_DESCRIPTOR m in _level.Movers.Entries)
            {
                if (m.Resource == null || m.RenderConstants == null)
                    continue;
                RenderableInstanceType type;
                try { type = m.GetRenderableType(); }
                catch { continue; }
                if (type != RenderableInstanceType.ENVIRONMENT &&
                    type != RenderableInstanceType.ENVIRONMENT_EXTRA &&
                    type != RenderableInstanceType.MISC)
                    continue;
                ulong key = ((ulong)m.Resource.composite_instance_id.AsUInt32 << 32) | m.Resource.resource_id.AsUInt32;
                if (!_retailModelParams.TryGetValue(key, out byte[] pristine))
                    continue;
                byte[] raw = m.RenderConstants.RawBytes;
                if (raw == null || raw.Length < 16)
                    continue;
                bool differs = false;
                for (int b = 0; b < 16; b++)
                    if (raw[b] != pristine[b]) { differs = true; break; }
                if (!differs)
                    continue;
                Array.Copy(pristine, raw, 16);
                m.RenderConstants.SetRawBytes(raw);
                carried++;
            }
            if (carried > 0)
                Console.WriteLine("Instancing: carried MODEL_PARAMS lightmap transforms for " + carried + " movers");

            // FX constant carry (see SnapshotModelParams): pristine GPU + render constants
            // verbatim for matched fogsphere/FX movers.
            if (_retailFxConstants != null && _retailFxConstants.Count > 0)
            {
                int fxCarried = 0;
                foreach (Movers.MOVER_DESCRIPTOR m in _level.Movers.Entries)
                {
                    if (m.Resource == null)
                        continue;
                    RenderableInstanceType type;
                    try { type = m.GetRenderableType(); }
                    catch { continue; }
                    if (type != RenderableInstanceType.FOGSPHERE &&
                        type != RenderableInstanceType.DYNAMICFX &&
                        type != RenderableInstanceType.DYNAMICFX_UNIQUE_MAT)
                        continue;
                    ulong key = ((ulong)m.Resource.composite_instance_id.AsUInt32 << 32) | m.Resource.resource_id.AsUInt32;
                    if (!_retailFxConstants.TryGetValue(key, out byte[][] pristine))
                        continue;
                    bool touched = false;
                    if (pristine[0] != null && m.GPUConstants != null)
                    {
                        m.GPUConstants.SetRawBytes(pristine[0]);
                        touched = true;
                    }
                    if (pristine[1] != null && m.RenderConstants != null)
                    {
                        m.RenderConstants.SetRawBytes(pristine[1]);
                        touched = true;
                    }
                    if (touched) fxCarried++;
                }
                if (fxCarried > 0)
                    Console.WriteLine("Instancing: carried FX constants for " + fxCarried + " movers");
            }

            // RequiresScript carry (see SnapshotModelParams): retail's per-mover answer for the
            // undecoded rule, all types.
            if (_retailRequiresScript != null && _retailRequiresScript.Count > 0)
            {
                int flagsCarried = 0;
                foreach (Movers.MOVER_DESCRIPTOR m in _level.Movers.Entries)
                {
                    if (m.Resource == null || m.Flags == null)
                        continue;
                    ulong key = ((ulong)m.Resource.composite_instance_id.AsUInt32 << 32) | m.Resource.resource_id.AsUInt32;
                    if (!_retailRequiresScript.TryGetValue(key, out bool pristine))
                        continue;
                    if (m.Flags.RequiresScript != pristine)
                    {
                        m.Flags.RequiresScript = pristine;
                        flagsCarried++;
                    }
                }
                if (flagsCarried > 0)
                    Console.WriteLine("Instancing: carried RequiresScript for " + flagsCarried + " movers");
            }

            // Runtime words carry (see SnapshotModelParams), all types.
            if (_retailRuntimeRefs != null && _retailRuntimeRefs.Count > 0)
            {
                int refsCarried = 0;
                foreach (Movers.MOVER_DESCRIPTOR m in _level.Movers.Entries)
                {
                    if (m.Resource == null)
                        continue;
                    ulong key = ((ulong)m.Resource.composite_instance_id.AsUInt32 << 32) | m.Resource.resource_id.AsUInt32;
                    if (!_retailRuntimeRefs.TryGetValue(key, out (byte[] refs, int index) pristine))
                        continue;
                    m.RuntimeRefs = pristine.refs;
                    m.RuntimeIndex = pristine.index;
                    refsCarried++;
                }
                if (refsCarried > 0)
                    Console.WriteLine("Instancing: carried runtime reference words for " + refsCarried + " movers");
            }

            // Zone carry (see SnapshotModelParams): retail's primary/secondary pair, all types.
            if (_retailZones != null && _retailZones.Count > 0)
            {
                int zonesCarried = 0, zonesChanged = 0;
                foreach (Movers.MOVER_DESCRIPTOR m in _level.Movers.Entries)
                {
                    if (m.Resource == null)
                        continue;
                    ulong key = ((ulong)m.Resource.composite_instance_id.AsUInt32 << 32) | m.Resource.resource_id.AsUInt32;
                    if (!_retailZones.TryGetValue(key, out (ShortGuid primary, ShortGuid secondary) pristine))
                        continue;
                    if (m.PrimaryZoneID != pristine.primary || m.SecondaryZoneID != pristine.secondary)
                    {
                        if (!KeepCarriedZones(pristine.primary, pristine.secondary, m.PrimaryZoneID, m.SecondaryZoneID))
                        {
                            zonesChanged++;
                            continue;
                        }
                        m.PrimaryZoneID = pristine.primary;
                        m.SecondaryZoneID = pristine.secondary;
                        zonesCarried++;
                    }
                }
                if (zonesCarried > 0)
                    Console.WriteLine("Instancing: carried zones for " + zonesCarried + " movers");
                if (zonesChanged > 0)
                    Console.WriteLine("Instancing: " + zonesChanged + " movers take their newly computed zones (their zone membership changed)");
            }

            // Collision-row zone + state-flag carry (see SnapshotModelParams).
            if (_retailCollisionZones != null && _retailCollisionZones.Count > 0 && _level.CollisionMaps?.Entries != null)
            {
                int colZonesCarried = 0, colZonesChanged = 0, colFlagsCarried = 0, colLayersMoved = 0;
                foreach (CollisionMaps.COLLISION_MAPPING row in _level.CollisionMaps.Entries)
                {
                    if (row?.Entity == null)
                        continue;
                    var ckey = (row.Entity.composite_instance_id.AsUInt32, row.Entity.entity_id.AsUInt32, row.ResourceGUID.AsUInt32);
                    if (!_retailCollisionZones.TryGetValue(ckey, out (ShortGuid zone, CollisionMaps.CollisionFlags flags) pristine))
                        continue;
                    //The game finds the zone a camera or player is in from the collision row under it, so a row left in the
                    //global zone by the carry keeps every zone around it from showing
                    if (row.ZoneID != pristine.zone)
                    {
                        if (KeepCarriedZones(pristine.zone, ShortGuid.Invalid, row.ZoneID, ShortGuid.Invalid))
                        {
                            row.ZoneID = pristine.zone;
                            colZonesCarried++;
                        }
                        else
                            colZonesChanged++;
                    }
                    // State byte only (GHOSTED/PRE_GHOSTED/FROZEN/PRE_FROZEN/REMOVED/...): the low
                    // bits pick the Havok host at build time, so they must stay what the instance
                    // was actually built with.
                    CollisionMaps.CollisionFlags carriedFlags =
                        (row.Flags & (CollisionMaps.CollisionFlags)0x00FFFFFF) |
                        (pristine.flags & (CollisionMaps.CollisionFlags)0xFF000000);
                    if (row.Flags != carriedFlags)
                    {
                        bool wasGhosted = (row.Flags & CollisionMaps.CollisionFlags.GHOSTED) != 0;
                        row.Flags = carriedFlags;
                        colFlagsCarried++;

                        /* The Havok instance picked its collision layer from the flags this row carried
                           before now, so a state byte that turns GHOSTED on or off has to take the layer
                           with it. Left behind, the row reads "ghosted" while the shape stays in a solid
                           layer: collision standing where nothing is drawn and nothing can be seen, which
                           is what walking into an invisible wall feels like. Only the layer moves - the
                           host compound is chosen from the WORLD bit, which this carry never touches. */
                        if (((carriedFlags & CollisionMaps.CollisionFlags.GHOSTED) != 0) != wasGhosted)
                            colLayersMoved += ApplyCollisionLayer(row, carriedFlags);
                    }
                }
                if (colZonesCarried > 0)
                    Console.WriteLine("Instancing: carried collision-row zones for " + colZonesCarried + " rows");
                if (colZonesChanged > 0)
                    Console.WriteLine("Instancing: " + colZonesChanged + " collision rows take their newly computed zones (their zone membership changed)");
                if (colFlagsCarried > 0)
                    Console.WriteLine("Instancing: carried collision-row flags for " + colFlagsCarried + " rows");
                if (colLayersMoved > 0)
                    Console.WriteLine("Instancing: moved " + colLayersMoved + " Havok instances to the collision layer their carried flags ask for");
                if (_collisionTypeCarried > 0)
                    Console.WriteLine("Instancing: carried collision storage class from the template row for " + _collisionTypeCarried + " rows");
            }

            // Resource-table order restore (see SnapshotModelParams): retail pairs return to
            // retail's index; purged retail rows are re-emitted in place; new pairs append.
            if (_retailResourceIndex != null && _retailResourceIndex.Count > 0 && _level.Resources?.Entries != null)
            {
                List<Resources.Resource> entries = _level.Resources.Entries;
                var slots = new Resources.Resource[Math.Max(entries.Count, _retailResourceIndex.Count)];
                var leftovers = new List<Resources.Resource>();
                int matched = 0;
                foreach (Resources.Resource r in entries)
                {
                    if (r == null) continue;
                    ulong rkey = ((ulong)r.composite_instance_id.AsUInt32 << 32) | r.resource_id.AsUInt32;
                    if (_retailResourceIndex.TryGetValue(rkey, out int idx) && slots[idx] == null)
                    {
                        slots[idx] = r;
                        matched++;
                    }
                    else
                        leftovers.Add(r);
                }
                // EntityInstanceIndex is POSITIONAL: the engine pairs table rows with its own instance
                // enumeration, so a retail row our save purged (FX templates etc.) must be re-emitted at
                // its retail index as a dangling placeholder - compacting shifts every later row onto the
                // wrong runtime entity.
                var keyAt = new ulong[_retailResourceIndex.Count];
                foreach (System.Collections.Generic.KeyValuePair<ulong, int> kv in _retailResourceIndex)
                    if (kv.Value >= 0 && kv.Value < keyAt.Length) keyAt[kv.Value] = kv.Key;
                var reordered = new List<Resources.Resource>(Math.Max(entries.Count, _retailResourceIndex.Count));
                int padded = 0;
                for (int i = 0; i < _retailResourceIndex.Count; i++)
                {
                    if (i < slots.Length && slots[i] != null) reordered.Add(slots[i]);
                    else
                    {
                        reordered.Add(new Resources.Resource
                        {
                            composite_instance_id = new ShortGuid((uint)(keyAt[i] >> 32)),
                            resource_id = new ShortGuid((uint)(keyAt[i] & 0xFFFFFFFF))
                        });
                        padded++;
                    }
                }
                foreach (Resources.Resource r in leftovers) reordered.Add(r);
                _level.Resources.Entries = reordered;
                Console.WriteLine("Instancing: restored retail resource-table order (" + matched + " of " +
                    _retailResourceIndex.Count + " at retail index, " + padded + " purged rows re-emitted, " +
                    leftovers.Count + " new appended)");
            }
        }

        /// <summary>
        /// Put a row's Havok instance into the collision layer its flags now ask for, in both the 32-
        /// and 64-bit packfiles - their instances run in step, slot for slot.
        /// </summary>
        private int ApplyCollisionLayer(CollisionMaps.COLLISION_MAPPING row, CollisionMaps.CollisionFlags flags)
        {
            HavokPackfile.CompoundInstance instance = row?.CollisionInstance;
            if (instance == null)
                return 0;

            uint layer = (flags & CollisionMaps.CollisionFlags.GHOSTED) != 0
                ? 0x12u
                : (uint)flags & (uint)CollisionMaps.CollisionFlags.COLLISION_TYPE_MASK;
            if (instance.FilterInfo == layer)
                return 0;

            instance.FilterInfo = layer;

            HavokPackfile.StaticCompoundShape hostMirror = _collisionMirror?.HostFor(flags);
            int slot = instance.Index;
            if (hostMirror != null && slot >= 0 && slot < hostMirror.Instances.Count)
                hostMirror.Instances[slot].FilterInfo = layer;

            return 1;
        }

        private void AddMover(InstancedEntity entity, Movers.MOVER_DESCRIPTOR mvr, bool isTemplate = false)
        {
            if (mvr == null || mvr.RenderableElements == null || mvr.RenderableElements.Count == 0)
                return;

            if (mvr.RenderableElements.Count > RenderableElements.MaxElementsPerInstance)
                WarnLongRun(entity, mvr.RenderableElements.Count);

            if (entity != null)
            {
                ApplyMoverFlags(mvr, entity, isTemplate);
                mvr.IsTemplate = isTemplate || IsHiddenByAncestorTemplate(entity);
                entity.Mover = mvr;
            }

            lock (_mvrLock)
            {
                //Retail's tool gives every instanced FX mover its OWN renderable entry - value duplicates
                //of the composite resource's run, one per placed instance. Sharing the resource's single
                //entry across all instances is the wrong shape, and the fogsphere gas carpet never
                //rendered under it.
                RenderableInstanceType renderType = RenderableInstanceType.MISC;
                try { renderType = mvr.GetRenderableType(); } catch { }
                if (!isTemplate && (renderType == RenderableInstanceType.FOGSPHERE ||
                                    renderType == RenderableInstanceType.DYNAMICFX ||
                                    renderType == RenderableInstanceType.DYNAMICFX_UNIQUE_MAT))
                    mvr.RenderableElements = _level.RenderableElements.RegisterDuplicateRun(mvr.RenderableElements);
                else
                    mvr.RenderableElements = _level.RenderableElements.EnsureRegistered(mvr.RenderableElements);
                _level.Movers.Entries.Add(mvr);
            }
        }

        /* A run longer than the game can hold draws part of its mesh and says nothing (see
           RenderableElements.MaxElementsPerInstance) - once per entity, however often it is placed */
        private readonly HashSet<(ShortGuid, ShortGuid)> _longRunsWarned = new HashSet<(ShortGuid, ShortGuid)>();

        private void WarnLongRun(InstancedEntity entity, int length)
        {
            lock (_longRunsWarned)
            {
                if (!_longRunsWarned.Add((entity?.Composite?.shortGUID ?? ShortGuid.Invalid, entity?.Entity?.shortGUID ?? ShortGuid.Invalid)))
                    return;
            }
            Warn((entity == null ? "a renderable" : DescribeForLog(entity)) + " draws " + length + " submeshes, but the game draws no more than " +
                 RenderableElements.MaxElementsPerInstance + " for one entity: in game only the first " + (length % 256) + " will show. " +
                 "Split the model into components of " + RenderableElements.MaxElementsPerInstance + " submeshes or fewer and place each one separately.");
        }

        //Utility to get the correct zone ID for a collision map entry
        private ShortGuid ResolveCollisionZoneId(InstancedEntity entity)
        {
            if (entity.PrimaryZone != ShortGuid.Invalid && entity.SecondaryZone != ShortGuid.Invalid && entity.PrimaryZone != entity.SecondaryZone)
                return ShortGuid.Invalid;

            if (entity.PrimaryZone == ShortGuid.Invalid)
                return GlobalZoneId;

            return entity.PrimaryZone;
        }

        //Utility to get correct zone for Mover entry
        private void ApplyMoverZones(Movers.MOVER_DESCRIPTOR mvr, InstancedEntity entity)
        {
            ShortGuid primary = entity.PrimaryZone;
            ShortGuid secondary = entity.SecondaryZone;
            if (primary == ShortGuid.Invalid)
                primary = GlobalZoneId;
            if (SwapTwoZoneMoverOrder && primary != ShortGuid.Invalid && secondary != ShortGuid.Invalid)
            {
                ShortGuid swap = primary;
                primary = secondary;
                secondary = swap;
            }
            mvr.PrimaryZoneID = primary;
            mvr.SecondaryZoneID = secondary;
        }

        //Attempt to calculate Stationary / Visible / RequiresScript for MVR
        private static void ApplyMoverFlags(Movers.MOVER_DESCRIPTOR mvr, InstancedEntity entity, bool isTemplate)
        {
            if (mvr?.Flags == null || entity == null)
                return;

            RenderableInstanceType renderType = RenderableInstanceType.MISC;
            try
            {
                if (mvr.RenderableElements != null && mvr.RenderableElements.Count > 0)
                    renderType = mvr.GetRenderableType();
            }
            catch { /* keep MISC */ }

            mvr.Flags.Stationary = renderType != RenderableInstanceType.DYNAMICFX && renderType != RenderableInstanceType.DYNAMICFX_UNIQUE_MAT;

            bool visible = entity.Bools.Get(ShortGuids.show_on_reset) && !isTemplate;
            if (visible && IsHiddenByAncestorTemplate(entity))
                visible = false;
            if (visible && IsRequiredAssetsContent(entity) && !IsRequiredAssetsVisibleException(renderType))
                visible = false;
            if (visible && IsPhysicsOrTemplatePath(entity))
                visible = false;
            if (visible && AncestorHasDisableDisplay(entity))
                visible = false;
            if (visible && !PassesLightOnGate(entity))
                visible = false;
            if (visible && IsAnimationAnchorEntity(entity))
                visible = false;
            mvr.Flags.Visible = visible;

            //Defaulting to true - the real rule is undecoded, and retail disagrees on a third of
            //ChallengeMap4's movers. Instancing.MoverRequiresScript flips it for testing.
            mvr.Flags.RequiresScript = MoverRequiresScript;
        }

        private static bool IsHiddenByAncestorTemplate(InstancedEntity entity)
        {
            for (InstancedEntity walk = entity; walk != null; walk = walk.ParentCompositeInstanceEntity)
            {
                if (walk.Bools.Has(ShortGuids.is_template) && walk.Bools.Get(ShortGuids.is_template))
                    return true;
            }
            return false;
        }

        private static bool IsRequiredAssetsVisibleException(RenderableInstanceType renderType)
        {
            return renderType == RenderableInstanceType.DYNAMICFX
                || renderType == RenderableInstanceType.DYNAMICFX_UNIQUE_MAT
                || renderType == RenderableInstanceType.MISC;
        }

        private static bool IsRequiredAssetsContent(InstancedEntity entity)
        {
            for (InstancedEntity walk = entity; walk != null; walk = walk.ParentCompositeInstanceEntity)
            {
                string name = walk.Composite?.name;
                if (string.IsNullOrEmpty(name))
                    continue;
                if (name.Replace('\\', '/').IndexOf("REQUIRED_ASSETS", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static bool IsPhysicsOrTemplatePath(InstancedEntity entity)
        {
            for (InstancedEntity walk = entity; walk != null; walk = walk.ParentCompositeInstanceEntity)
            {
                string name = walk.Composite?.name;
                if (string.IsNullOrEmpty(name))
                    continue;
                string path = name.Replace('\\', '/').ToUpperInvariant();
                if (path.Contains("/PHYSICS/") || path.Contains("TEMPLATE"))
                    return true;
            }
            return false;
        }

        private static bool AncestorHasDisableDisplay(InstancedEntity entity)
        {
            for (InstancedEntity walk = entity?.ParentCompositeInstanceEntity; walk != null; walk = walk.ParentCompositeInstanceEntity)
            {
                if (walk.Bools.Has(ShortGuids.disable_display) && walk.Bools.Get(ShortGuids.disable_display))
                    return true;
            }
            return false;
        }

        private static bool PassesLightOnGate(InstancedEntity entity)
        {
            if (!(entity?.Entity is FunctionEntity fe) || fe.function != FunctionType.LightReference)
                return true;

            if (entity.Bools.Has(ShortGuids.light_on_reset) && !entity.Bools.Get(ShortGuids.light_on_reset))
                return false;

            return true;
        }

        // Reads an ubershader's named PARAMETER off the entity, in the shape the material's constant
        // slots want it. A parameter the entity does not itself supply returns null so the material being
        // replaced keeps its own value.
        private static MaterialFactory.ParameterLookup EntityShaderParameters(InstancedEntity entity, SHADER_LIST ubershader)
        {
            return (name, width) =>
            {
                if (MaterialFactory.NotBakedIntoMaterial(ubershader, name))
                    return null;
                ShortGuid guid = ShortGuidUtils.Generate(name);
                bool authored = entity.Entity?.GetParameter(guid) != null ||
                                (entity.Floats.Links?.ContainsKey(guid) ?? false) ||
                                (entity.Integers.Links?.ContainsKey(guid) ?? false) ||
                                (entity.Vectors.Links?.ContainsKey(guid) ?? false);
                if (!authored)
                    return null;

                if (width == 1)
                {
                    //An integer parameter (DRAW_PASS, PARTICLE_COUNT) lives in its own table.
                    float scalar = entity.Floats.Values.ContainsKey(guid) || (entity.Floats.Links?.ContainsKey(guid) ?? false)
                        ? entity.Floats.Get(guid) : entity.Integers.Get(guid);
                    return new[] { MaterialFactory.ConvertParameter(ubershader, name, scalar) };
                }

                Vector3 raw = entity.Vectors.Get(guid);
                if (MaterialFactory.TreatAsUnauthored(ubershader, name, new[] { raw.X, raw.Y, raw.Z }))
                    return null;
                Vector3 vector = raw * MaterialFactory.VectorScale(ubershader, name);
                float[] result = new float[width];
                if (width > 0) result[0] = vector.X;
                if (width > 1) result[1] = vector.Y;
                if (width > 2) result[2] = vector.Z;
                if (width > 3) result[3] = 1.0f;
                return result;
            };
        }

        // Give a volume the material its own parameters call for. Its shader's feature mask IS those
        // parameters, and its constants are the ubershader's named parameters - regenerating every
        // ChallengeMap4 volume from its entity reproduces retail's material exactly. Returns the run
        // unchanged when nothing needs to change, or when the level has no shader for the combination.
        /// <summary>
        /// Draw this run on one of the level's required models. The FX and light entities pick their
        /// mesh from their own parameters - a light's proxy volume by type, a fog box's by geometry
        /// type - rather than from whatever renderable happens to be authored on the composite.
        /// A level missing the model is reported once and left alone rather than losing its mover.
        /// </summary>
        private List<RenderableElements.Element> UseRequiredModel(List<RenderableElements.Element> reds, RequiredModels.Model model)
        {
            if (_materialFactory == null) return reds;
            Models.CS2.Component.LOD.Submesh submesh = RequiredModels.Resolve(_level?.Models, model);
            if (submesh == null)
            {
                if (_missingRequiredModels.Add(model))
                    Warn("this level has no " + model + " - movers that need it keep their authored mesh");
                return reds;
            }
            return _materialFactory.WithModel(reds, submesh);
        }
        private readonly HashSet<RequiredModels.Model> _missingRequiredModels = new HashSet<RequiredModels.Model>();

        //A CA_FOGPLANE material the level holds, to build an editor-made fog box's run from: a retail fog box's own
        //(FOGBOX_...) by preference, else any. Looked up once per build.
        private Materials.Material FogPlaneTemplate()
        {
            if (_fogPlaneTemplateLooked) return _fogPlaneTemplate;
            _fogPlaneTemplateLooked = true;
            List<Materials.Material> fog = _level?.Materials?.Entries?.Where(m => m?.Shader != null && m.Shader.Ubershader == SHADER_LIST.CA_FOGPLANE).ToList();
            _fogPlaneTemplate = fog?.FirstOrDefault(m => m.Name != null && m.Name.StartsWith("FOGBOX_")) ?? fog?.FirstOrDefault();
            return _fogPlaneTemplate;
        }
        private Materials.Material _fogPlaneTemplate;
        private bool _fogPlaneTemplateLooked;

        //A CA_FOGSPHERE material the level holds, for an editor-made fog sphere: a FOGSPHERE_ one by preference.
        private Materials.Material FogSphereTemplate()
        {
            if (_fogSphereTemplateLooked) return _fogSphereTemplate;
            _fogSphereTemplateLooked = true;
            List<Materials.Material> fog = _level?.Materials?.Entries?.Where(m => m?.Shader != null && m.Shader.Ubershader == SHADER_LIST.CA_FOGSPHERE).ToList();
            _fogSphereTemplate = fog?.FirstOrDefault(m => m.Name != null && m.Name.StartsWith("FOGSPHERE_")) ?? fog?.FirstOrDefault();
            return _fogSphereTemplate;
        }
        private Materials.Material _fogSphereTemplate;
        private bool _fogSphereTemplateLooked;

        private static void GiveFogEntityItsRun(FunctionEntity fog, List<RenderableElements.Element> run)
        {
            if (fog == null || run == null || run.Count == 0) return;
            lock (fog)
            {
                ResourceReference resource = fog.GetResource(ResourceType.RENDERABLE_INSTANCE, true);
                if (resource != null && resource.RenderableInstance != null && resource.RenderableInstance.Count != 0) return;
                if (resource == null)
                    resource = fog.GetParameter(ShortGuids.resource)?.content is cResource parameter
                        ? parameter.AddResource(ResourceType.RENDERABLE_INSTANCE)
                        : fog.AddResource(ResourceType.RENDERABLE_INSTANCE);
                resource.RenderableInstance = run;
                if (fog.GetParameter(ShortGuids.position)?.content is cTransform transform)
                {
                    resource.position = transform.position;
                    resource.rotation = transform.rotation;
                }
            }
        }

        private List<RenderableElements.Element> ApplyShaderFeatureMaterial(List<RenderableElements.Element> reds, InstancedEntity entity, long features)
        {
            if (_materialFactory == null || reds == null || reds.Count != 1 || reds[0]?.Material?.Shader == null)
                return reds;

            SHADER_LIST ubershader = reds[0].Material.Shader.Ubershader;
            string prefix = ubershader == SHADER_LIST.CA_FOGSPHERE ? "FOGSPHERE_"
                          : ubershader == SHADER_LIST.CA_FOGPLANE ? "FOGBOX_"
                          : ubershader == SHADER_LIST.CA_EFFECT_OVERLAY ? "SURFACE_EFFECT_" : null;
            Materials.Material material = _materialFactory.GetShaderFeatureMaterial(
                reds[0].Material, features, prefix, EntityShaderParameters(entity, ubershader), DescribeForLog(entity));
            return material == null ? reds : _materialFactory.ApplyMaterial(reds, material);
        }

        // Give an FX emitter the material its own parameters call for. The shader stays the one the
        // composite authored - nothing here computes CA_PARTICLE features - but the constants are
        // rebuilt, because they ARE the emitter's parameters and retail bakes each instance's own values
        // into a material of its own.
        //
        // An emitter with unique_material set gets a material nobody else shares, which is what the
        // offline flags value of 1 marks, so those are never deduplicated against an existing entry.
        private List<RenderableElements.Element> ApplyFxMaterial(List<RenderableElements.Element> reds, InstancedEntity entity)
        {
            if (_materialFactory == null || reds == null || reds.Count != 1 || reds[0]?.Material?.Shader == null)
                return reds;

            Materials.Material template = reds[0].Material;
            bool unique = entity.Bools.Get(ShortGuids.unique_material);
            string name = null;
            if (unique)
            {
                //Retail's shape is {material guid}_{per emitter}_{per instance}; keep everything up
                //to the last group and put this instance's id in its place.
                string stem = template.Name ?? "FX";
                int lastUnderscore = stem.LastIndexOf('_');
                if (lastUnderscore > 32) stem = stem.Substring(0, lastUnderscore);
                name = stem + "_" + (entity.ThisCompositeInstance?.InstanceID.AsUInt32 ?? 0).ToString("X8");

                //When the level already ships a material with this exact name, THIS instance is the one
                //it was authored for - use it rather than regenerating. Regenerating collided with the
                //shipped name (ClaimName suffixed it "[000000]") and detached the mover's REDS run from
                //the material the Commands-side resource still points at; the engine then never drew
                //the emitter.
                if (name == template.Name)
                    return reds;
                Materials.Material shipped = _materialFactory.FindByName(name);
                if (shipped != null)
                    return _materialFactory.ApplyMaterial(reds, shipped);
            }

            //The offline dword is cleared, never set. Retail ships 0 on EVERY emitter mover, while some
            //composite materials carry a 1 that the shipped copy does not - so the 1 lives only on an
            //authored material and means "this needs its own copy": an instruction to the build, spent
            //once the copy exists, not a property of the copy. Writing it onto the instance was tried
            //and is wrong.
            Materials.Material material = _materialFactory.GetShaderFeatureMaterial(
                template, template.Shader.UbershaderFeatureFlags, null,
                EntityShaderParameters(entity, template.Shader.Ubershader), DescribeForLog(entity), !unique, name,
                clearOfflineFlags: true);
            return material == null ? reds : _materialFactory.ApplyMaterial(reds, material);
        }

        //"composite / entity name" for a warning line, best-effort - never worth throwing over.
        private static string DescribeForLog(InstancedEntity entity)
        {
            if (entity == null)
                return "";
            string name = null;
            try { name = entity.Level?.Commands?.Utils?.GetEntityName(entity.Composite, entity.Entity); }
            catch { }
            return (entity.Composite?.name ?? "?") + " / " + (string.IsNullOrEmpty(name) ? entity.Entity?.shortGUID.ToByteString() : name);
        }

        private static bool IsAnimationAnchorEntity(InstancedEntity entity)
        {
            string name = null;
            try { name = entity.Level?.Commands?.Utils?.GetEntityName(entity.Composite, entity.Entity); }
            catch { }
            if (string.IsNullOrEmpty(name))
                return false;
            return name.IndexOf("Animation_Anchor", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        //TEMP TEST CODE - remove this eventually - need to figure out how frozen actually works. this just goes for the most popular option.
        private bool _applyDefaultFrozen = true;
        private static int _collisionTypeCarried;
        public bool ApplyDefaultFrozen => _applyDefaultFrozen;
        public static bool ShouldApplyFrozen(IList<CollisionMaps.COLLISION_MAPPING> retailRows)
        {
            int nonGhost = 0, nonGhostFrozen = 0;
            if (retailRows == null)
                return true;
            foreach (CollisionMaps.COLLISION_MAPPING row in retailRows)
            {
                if (row?.Entity == null || row.Entity.composite_instance_id.AsUInt32 == 0)
                    continue;
                uint f = (uint)row.Flags;
                if ((f & (uint)CollisionMaps.CollisionFlags.PREBUILT) == 0)
                    continue;
                if ((f & (uint)CollisionMaps.CollisionFlags.FIXED) == 0)
                    continue;
                if ((f & (uint)CollisionMaps.CollisionFlags.GHOSTED) != 0)
                    continue;
                nonGhost++;
                if ((f & (uint)CollisionMaps.CollisionFlags.FROZEN) != 0)
                    nonGhostFrozen++;
            }
            if (nonGhost < 10)
                return true;
            return nonGhostFrozen * 2 >= nonGhost;
        }

        //Calculate collision flags 
        private CollisionMaps.CollisionFlags BuildInstanceCollisionFlags(InstancedEntity entity, bool deleteBallistic, bool forceGhosted, Materials.Material material = null, bool? applyDefaultFrozenOverride = null)
        {
            CollisionMaps.CollisionFlags flags = CollisionMaps.CollisionFlags.FIXED | CollisionMaps.CollisionFlags.PREBUILT;

            if (deleteBallistic)
                flags |= CollisionMaps.CollisionFlags.STANDARD_ONLY;

            bool enable = !entity.Bools.Has(ShortGuids.enable_on_reset) || entity.Bools.Get(ShortGuids.enable_on_reset);
            bool ghosted = forceGhosted || !enable;
            if (ghosted)
            {
                flags |= CollisionMaps.CollisionFlags.GHOSTED;
                flags |= CollisionMaps.CollisionFlags.PRE_GHOSTED;
            }

            bool applyDefaultFrozen = applyDefaultFrozenOverride ?? _applyDefaultFrozen;
            if (ghosted || applyDefaultFrozen)
            {
                flags |= CollisionMaps.CollisionFlags.FROZEN;
                flags |= CollisionMaps.CollisionFlags.PRE_FROZEN;
            }

            if (entity.Bools.Has(ShortGuids.report_sliding) && entity.Bools.Get(ShortGuids.report_sliding))
                flags |= CollisionMaps.CollisionFlags.REPORT_SLIDING;
            if (entity.Bools.Has(ShortGuids.soft_collision) && entity.Bools.Get(ShortGuids.soft_collision))
                flags |= CollisionMaps.CollisionFlags.SOFT_COLLISION;
            if (entity.Bools.Has(ShortGuids.force_keyframed) && entity.Bools.Get(ShortGuids.force_keyframed))
                flags |= CollisionMaps.CollisionFlags.FORCE_KEYFRAMED;
            if (entity.Bools.Has(ShortGuids.force_transparent) && entity.Bools.Get(ShortGuids.force_transparent))
                flags |= CollisionMaps.CollisionFlags.FORCE_TRANSPARENT;

            //This is a bit of a bodge because I can't get any useful metadata from these materials, so just using their name for now.
            if (material?.Name == "Collision->Collision" ||
                material?.Name == "AudioCollision->AudioCollision" ||
                material?.Name == "WindowCollision->WindowCollision" ||
                material?.Name == "COLLISION_ONLY")
            {
                flags |= CollisionMaps.CollisionFlags.WORLD;
                if (material?.Name != "AudioCollision->AudioCollision")
                    flags |= CollisionMaps.CollisionFlags.BALLISTIC;

                if (material?.Name == "WindowCollision->WindowCollision")
                    flags |= (CollisionMaps.CollisionFlags)CollisionMaps.CollisionType.TRANSPARENT;
                else if (material?.Name == "AudioCollision->AudioCollision")
                    flags |= (CollisionMaps.CollisionFlags)CollisionMaps.CollisionType.SOUND;
                else
                    flags |= (CollisionMaps.CollisionFlags)CollisionMaps.CollisionType.STANDARD;
            }
            else if (material?.Name != null && material.Name.Length != 0)
            {
                flags |= CollisionMaps.CollisionFlags.BALLISTIC;
                flags |= (CollisionMaps.CollisionFlags)CollisionMaps.CollisionType.BALLISTICS;
            }

            return flags;
        }

        private void GenerateInstances(Composite composite, EntityPath path, InstancedComposite compositeInstance, InstancedComposite parentCompositeInstance, InstancedEntity parentCompositeInstanceEntity, List<InstancedAlias> aliases, bool underShared, List<ShortGuid> sharedRelativePath)
        {
            //todo - when this logic is more complete, i need to add a whitelist which means that unused entity and parameter types are ignored to save on memory overhead

            List<InstancedAlias> localAliases = new List<InstancedAlias>(aliases);

            //First, create all 'instanced entity' objects - these populate their default bool values on creation
            var entities = composite.GetEntities();
            compositeInstance.Entities = new List<InstancedEntity>(entities.Count);
            Dictionary<ShortGuid, InstancedEntity> entityByGuid = new Dictionary<ShortGuid, InstancedEntity>(entities.Count);
            var entityArray = entities.ToArray();
            var instances = new InstancedEntity[entityArray.Length];
            var aliasList = new List<InstancedAlias>();
            Parallel.For(0, entityArray.Length, i =>
            {
                Entity entity = entityArray[i];
                EntityPath pathToThisEntity = path.CopyWithNextStep(entity.shortGUID);

                InstancedEntity newInstance = new InstancedEntity(_level, composite, entity, pathToThisEntity, _parameterCache, _entityLookupCache);
                newInstance.ParentCompositeInstanceEntity = parentCompositeInstanceEntity;
                newInstance.ParentCompositeInstance = parentCompositeInstance;
                newInstance.ThisCompositeInstance = compositeInstance;
                instances[i] = newInstance;

                //Keep track of aliases
                if (entity.variant == EntityVariant.ALIAS)
                {
                    lock (aliasList)
                    {
                        InstancedAlias alias = new InstancedAlias() { ActivePath = ((AliasEntity)entity).alias.path.ToList(), InstancedInfo = newInstance };
                        aliasList.Add(alias);
                    }
                }
            });

            //Add instances to collections
            for (int i = 0; i < instances.Length; i++)
            {
                compositeInstance.Entities.Add(instances[i]);
                entityByGuid[entityArray[i].shortGUID] = instances[i];
            }
            localAliases.InsertRange(0, aliasList);

            //Next, hook up the instanced entity links as references
            Parallel.ForEach(compositeInstance.Entities, entity =>
            {
                entity.PopulateLinks(compositeInstance.Entities, entityByGuid);
            });

            //Now, split all the aliases up by the first part of their path so that we can apply them
            Dictionary<ShortGuid, List<InstancedAlias>> trackedAliases = new Dictionary<ShortGuid, List<InstancedAlias>>();
            foreach (InstancedAlias alias in localAliases)
            {
                if (alias.ActivePath.Count == 0)
                    continue;

                ShortGuid currentStep = alias.ActivePath[0];
                alias.ActivePath.RemoveAt(0);

                if (alias.ActivePath.Count == 0 || alias.ActivePath[0] == ShortGuid.Invalid)
                {
                    //We've arrived at the entity within this composite, apply the data out
                    if (entityByGuid.TryGetValue(currentStep, out InstancedEntity toApply))
                    {
                        toApply.ApplyAlias(alias);
                    }
                }
                else
                {
                    //Otherwise, just keep a track of the alias with its newly updated path to use further down
                    if (!trackedAliases.TryGetValue(currentStep, out List<InstancedAlias> aliasList2))
                    {
                        aliasList2 = new List<InstancedAlias>();
                        trackedAliases[currentStep] = aliasList2;
                    }
                    aliasList2.Add(alias);
                }
            }

            //Order here is whatever the threads produce; OrderInstancesDeterministically fixes it up.
            lock (_allInstancesLock)
            {
                foreach (var entity in compositeInstance.Entities)
                    AllEntities.Add(entity);
                AllComposites.Add(compositeInstance);
            }

            //Now, traverse down in to any child composites, and rinse and repeat
            List<(FunctionEntity function, Composite child, List<InstancedAlias> childAliases, EntityPath newPath, InstancedEntity instancedEnt, bool childUnderShared, List<ShortGuid> childSharedPath)> childComposites = new List<(FunctionEntity, Composite, List<InstancedAlias>, EntityPath, InstancedEntity, bool, List<ShortGuid>)>();
            foreach (FunctionEntity function in composite.functions)
            {
                if (function.function.IsFunctionType)
                    continue;

                Composite child = _level.Commands.GetComposite(function.function);
                if (child == null)
                    continue;

                if (!trackedAliases.TryGetValue(function.shortGUID, out List<InstancedAlias> childAliases))
                    childAliases = new List<InstancedAlias>();

                EntityPath newPath = path.CopyWithNextStep(function.shortGUID);

                if (!entityByGuid.TryGetValue(function.shortGUID, out InstancedEntity instancedEnt))
                    continue;

                if (_sceneVisitor != null)
                {
                    if (child == composite) throw new InvalidDataException("Recursive composite: " + child.name);
                    for (var ancestor = parentCompositeInstanceEntity; ancestor != null; ancestor = ancestor.ParentCompositeInstanceEntity)
                        if (ancestor.Composite == child) throw new InvalidDataException("Recursive composite: " + child.name);
                }

                //Once an is_shared entity is hit, instance IDs are re-rooted at that entity
                bool thisIsShared = instancedEnt.Bools.Get(ShortGuids.is_shared);
                bool childUnderShared;
                List<ShortGuid> childSharedPath;
                if (thisIsShared)
                {
                    childUnderShared = true;
                    childSharedPath = new List<ShortGuid> { function.shortGUID };
                }
                else if (underShared)
                {
                    childUnderShared = true;
                    childSharedPath = new List<ShortGuid>(sharedRelativePath);
                    childSharedPath.Add(function.shortGUID);
                }
                else
                {
                    childUnderShared = false;
                    childSharedPath = null;
                }

                InstancedComposite newInstance = new InstancedComposite();
                if (childUnderShared)
                    newInstance.InstanceID = childSharedPath.GenerateCompositeInstanceID(false, ShortGuid.Invalid);
                else
                    newInstance.InstanceID = newPath.GenerateCompositeInstanceID(false);
                newInstance.Composite = child;

                instancedEnt.ChildCompositeInstance = newInstance;
                newInstance.Opener = instancedEnt;
                childComposites.Add((function, child, childAliases, newPath, instancedEnt, childUnderShared, childSharedPath));
            }
            Parallel.ForEach(childComposites, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, childInfo =>
            {
                GenerateInstances(childInfo.child, childInfo.newPath, childInfo.instancedEnt.ChildCompositeInstance,
                    compositeInstance, childInfo.instancedEnt, childInfo.childAliases, childInfo.childUnderShared, childInfo.childSharedPath);
            });
        }

        private void ProcessInstances(InstancedComposite composite, bool isTemplate, bool isShared, bool isRequiredAssets, bool deleteStandardCollision, bool deleteBallisticCollision, bool isDeleted)
        {
            if (composite.Composite.shortGUID == _globalGUID)
                return;

            //Handle root ordering a bit different to more closely match retail
            bool isRoot = ReferenceEquals(composite, Root);

            List<InstancedEntity> pakOrder = new List<InstancedEntity>();
            List<InstancedEntity> composites = new List<InstancedEntity>();
            List<InstancedEntity> functionTypes = new List<InstancedEntity>();
            foreach (InstancedEntity entity in composite.Entities)
            {
                if (entity.Entity.variant != EntityVariant.FUNCTION)
                    continue;
                pakOrder.Add(entity);
                FunctionEntity fe = (FunctionEntity)entity.Entity;
                if (fe.function.IsFunctionType)
                    functionTypes.Add(entity);
                else
                    composites.Add(entity);
            }

            if (isRoot)
            {
                /* Child composites in LIST ORDER, and it matters more than ordering usually does.
                 * A composite marked is_shared is instanced once and the FIRST arrival claims it, so
                 * the order the root's children are walked in decides which occurrence owns the whole
                 * subtree below it - and that is what the shipped MVR and the baked radiosity are
                 * keyed on. List order is the order they were authored in, which is retail's, and it
                 * reproduces retail's mover set exactly. Sorting by entity id does too, but only by
                 * luck: entity ids of content added later are random, so a sort can drop a newly
                 * placed composite ahead of the level's own and hand it the claim - placing a single
                 * Hiding_Cupboard took Hiding_logic_common off ENVIRONMENT's Hiding_Door, dropped the
                 * movers underneath it and faulted the level on load. List order cannot: anything
                 * added is appended, so the level's own content is always reached first. */
                foreach (InstancedEntity entity in composites)
                    ProcessInstanceEntityAndChildren(entity, isTemplate, isShared, isRequiredAssets, deleteStandardCollision, deleteBallisticCollision, isDeleted);
                foreach (InstancedEntity entity in functionTypes)
                    ProcessInstanceEntityAndChildren(entity, isTemplate, isShared, isRequiredAssets, deleteStandardCollision, deleteBallisticCollision, isDeleted);
            }
            else
            {
                foreach (InstancedEntity entity in pakOrder)
                    ProcessInstanceEntityAndChildren(entity, isTemplate, isShared, isRequiredAssets, deleteStandardCollision, deleteBallisticCollision, isDeleted);
            }
        }

        private void ProcessInstanceEntityAndChildren(InstancedEntity entity, bool isTemplate, bool isShared, bool isRequiredAssets, bool deleteStandardCollision, bool deleteBallisticCollision, bool isDeleted)
        {
            FunctionEntity function = (FunctionEntity)entity.Entity;
            if (function.function.IsFunctionType)
                ProcessEntity(entity, isTemplate, isRequiredAssets, deleteStandardCollision, deleteBallisticCollision, isDeleted, isShared);

            if (entity.ChildCompositeInstance == null)
                return;

            bool thisIsDeleted = isDeleted || entity.Bools.Get(ShortGuids.deleted) || (entity.Bools.Has(ShortGuids.delete_me) && entity.Bools.Get(ShortGuids.delete_me));
            bool thisIsTemplate = isTemplate || entity.Bools.Get(ShortGuids.is_template);

            bool thisIsShared = entity.Bools.Get(ShortGuids.is_shared);
            if (thisIsShared && !isRequiredAssets && !thisIsDeleted)
            {
                if (_sharedComposites.Contains(entity.ChildCompositeInstance.Composite.shortGUID))
                {
                    if (LogSharedSkips)
                        Console.WriteLine("  [shared] SKIP " + entity.ChildCompositeInstance.Composite.name +
                                          "  inst " + entity.ChildCompositeInstance.InstanceID.ToString() +
                                          "  by ent " + entity.Entity.shortGUID.ToString() +
                                          "  in " + (entity.Composite != null ? entity.Composite.name : "?") +
                                          "  pakIndex " + PakIndexOf(entity.Composite));
                    return;
                }
                if (!thisIsTemplate)
                {
                    _sharedComposites.Add(entity.ChildCompositeInstance.Composite.shortGUID);
                    if (LogSharedSkips)
                        Console.WriteLine("  [shared] WALK " + entity.ChildCompositeInstance.Composite.name +
                                          "  inst " + entity.ChildCompositeInstance.InstanceID.ToString() +
                                          "  by ent " + entity.Entity.shortGUID.ToString() +
                                          "  in " + (entity.Composite != null ? entity.Composite.name : "?") +
                                          "  pakIndex " + PakIndexOf(entity.Composite));
                }
            }

            ProcessInstances(
                entity.ChildCompositeInstance,
                thisIsTemplate,
                isRequiredAssets ? false : (isShared || thisIsShared),
                isRequiredAssets,
                deleteStandardCollision || entity.Bools.Get(ShortGuids.delete_standard_collision),
                deleteBallisticCollision || entity.Bools.Get(ShortGuids.delete_ballistic_collision),
                thisIsDeleted);
        }

        private List<RenderableElements.Element> ResolveModelRun(InstancedEntity entity, out MaterialMappings.MaterialMapping mapping)
        {
            List<RenderableElements.Element> ogReds = ((FunctionEntity)entity.Entity).GetResource(ResourceType.RENDERABLE_INSTANCE, true)?.RenderableInstance;
            mapping = MaterialRemappingUtils.TryResolveMappingForModelReference(_level, entity);
            var reds = MaterialRemappingUtils.ApplyMapping(_level, mapping, ogReds);
            if (entity.Strings.Has(ShortGuids.material) || (entity.Strings.Links != null && entity.Strings.Links.ContainsKey(ShortGuids.material)))
            {
                string materialOverride = entity.Strings.Get(ShortGuids.material);
                if (materialOverride != "" && materialOverride != null)
                    reds = MaterialRemappingUtils.ApplyMaterialParameterOverride(_level, materialOverride, reds);
            }

            /* A remap may change how a mover LOOKS, never which renderable instance
             * LIST it joins. The engine keeps one list per RenderableInstanceType and
             * retail's baked radiosity indexes into it, so a mover moving between
             * ENVIRONMENT and ENVIRONMENT_EXTRA renumbers that list and
             * RADIOSITY::pr_load_runtime_data then binds a slice to an instance that
             * is not there. That is the ChallengeMap5 / ChallengeMap14 load crash:
             * four Train_side movers whose three-part authored name now matches a
             * mapping keyed on the two-part form (StripAuthoringSlot) and resolves to
             * a target with no APPROXIMATE_LIGHTING. Retail leaves those movers on
             * their authored material, so when the type would move, so do we. */
            if (reds != null && ogReds != null && !ReferenceEquals(reds, ogReds))
            {
                RenderableInstanceType? wasType = SafeRenderableType(ogReds);
                RenderableInstanceType? nowType = SafeRenderableType(reds);
                //Only the LOSING direction. A remap that gains the class (a sign
                //placeholder resolving to real emissive signage) is the remap doing its
                //job and retail ships the result; a remap that drops it is the
                //StripAuthoringSlot over-match retail does not apply.
                if (wasType == RenderableInstanceType.ENVIRONMENT_EXTRA &&
                    nowType == RenderableInstanceType.ENVIRONMENT)
                {
                    reds = ogReds;
                    System.Threading.Interlocked.Increment(ref _remapTypeReverts);
                }
            }
            return reds;
        }

        private void ProcessEntity(InstancedEntity entity, bool isTemplate, bool isRequiredAssets, bool deleteStandardCollision, bool deleteBallisticCollision, bool isDeleted, bool isShared)
        {
            if (entity.Entity.variant != EntityVariant.FUNCTION)
                return;

            FunctionEntity function = (FunctionEntity)entity.Entity;
            if (!function.function.IsFunctionType)
                return;

            isDeleted = isDeleted || (entity.Bools.Has(ShortGuids.deleted) && entity.Bools.Get(ShortGuids.deleted)) || (entity.Bools.Has(ShortGuids.delete_me) && entity.Bools.Get(ShortGuids.delete_me));

            if (_sceneVisitor != null)
            {
                if (isDeleted || isTemplate || isRequiredAssets || entity.Bools.Get(ShortGuids.is_template)) return;
                switch (function.function.AsFunctionType)
                {
                    case FunctionType.ModelReference:
                        var template = function.GetResource(ResourceType.COLLISION_MAPPING, true)?.CollisionMapping;
                        var proxy = template?.CollisionProxy;
                        if (proxy != null)
                        {
                            var storage = template.Flags & CollisionMaps.CollisionFlags.STORAGE_TYPE_MASK;
                            if (storage == 0)
                                storage = BuildInstanceCollisionFlags(entity, false, false, template.Material);
                            // As in the bake, WORLD takes precedence when both storage bits are set.
                            bool standard = (storage & CollisionMaps.CollisionFlags.WORLD) != 0;
                            if (standard ? deleteStandardCollision || entity.Bools.Get(ShortGuids.delete_standard_collision)
                                         : deleteBallisticCollision || entity.Bools.Get(ShortGuids.delete_ballistic_collision))
                                proxy = null;
                        }
                        _sceneVisitor(entity, ResolveModelRun(entity, out _), proxy);
                        break;
                    case FunctionType.LightReference:
                    case FunctionType.CollisionBarrier:
                        _sceneVisitor(entity, null, null);
                        break;
                }
                return;
            }

            switch (function.function.AsFunctionType)
            {
                case FunctionType.CAGEAnimation:

                    break;
                case FunctionType.CameraPlayAnimation:

                    break;
                case FunctionType.Character:

                    break;
                case FunctionType.CMD_GoTo:

                    break;
                case FunctionType.CMD_GoToCover:

                    break;
                case FunctionType.CMD_MoveTowards:

                    break;
                case FunctionType.CMD_PlayAnimation:

                    break;
                case FunctionType.CollisionBarrier:
                    bool static_collision = entity.Bools.Get(ShortGuids.static_collision);
                    if (!isDeleted && !isTemplate && !isRequiredAssets && static_collision)
                    {
                        if (function.GetResource(ResourceType.COLLISION_MAPPING) != null) // note - we should add if the resource exists, even if it doesn't map to a valid collision mapping entry
                        {
                            AddResourceEntry(entity);
                        }

                    }
                    if (!isDeleted && !isTemplate && static_collision)
                    {
                        CollisionMaps.CollisionType collisionType = CollisionMaps.CollisionType.STANDARD;
                        switch ((COLLISION_TYPE)entity.EnumIndexes.Get(ShortGuids.collision_type))
                        {
                            case COLLISION_TYPE.CAMERA_COL:
                                collisionType = CollisionMaps.CollisionType.CAMERA;
                                break;
                            case COLLISION_TYPE.LINE_OF_SIGHT_COL:
                                collisionType = CollisionMaps.CollisionType.PATH_CLOSED;
                                break;
                            case COLLISION_TYPE.UI:
                                collisionType = CollisionMaps.CollisionType.UI;
                                break;
                            case COLLISION_TYPE.PLAYER_COL:
                                collisionType = CollisionMaps.CollisionType.PLAYER_ONLY;
                                break;
                            case COLLISION_TYPE.PHYSICS_COL:
                                collisionType = CollisionMaps.CollisionType.AGAINST_DYNAMIC_SIMULATED;
                                break;
                            case COLLISION_TYPE.TRANSPARENT_COL:
                                collisionType = CollisionMaps.CollisionType.TRANSPARENT;
                                break;
                        }

                        CollisionMaps.CollisionFlags barrierFlags = CollisionMaps.CollisionFlags.WORLD | CollisionMaps.CollisionFlags.FIXED | CollisionMaps.CollisionFlags.PREBUILT | (CollisionMaps.CollisionFlags)collisionType;
                        bool barrierEnable = !entity.Bools.Has(ShortGuids.enable_on_reset) || entity.Bools.Get(ShortGuids.enable_on_reset);
                        bool barrierGhosted = !barrierEnable;
                        if (barrierGhosted)
                        {
                            barrierFlags |= CollisionMaps.CollisionFlags.GHOSTED;
                            barrierFlags |= CollisionMaps.CollisionFlags.PRE_GHOSTED;
                        }

                        //Barriers are frozen in retail on essentially all levels
                        barrierFlags |= CollisionMaps.CollisionFlags.FROZEN;
                        barrierFlags |= CollisionMaps.CollisionFlags.PRE_FROZEN;

                        CollisionMaps.COLLISION_MAPPING newMap = new CollisionMaps.COLLISION_MAPPING()
                        {
                            Entity = entity.Handle,
                            Flags = barrierFlags,
                            ResourceGUID = GetResourceID(entity),
                            ZoneID = ResolveCollisionZoneId(entity)
                        };
                        if (!isRequiredAssets)
                        {
                            newMap.CollisionInstance = AllocateHavokBoxInstance(entity, barrierFlags);
                            lock (_collisionMapsLock)
                            {
                                _level.CollisionMaps.Entries.Add(newMap);
                            }
                        }
                    }
                    break;
                case FunctionType.ColourCorrectionTransition:

                    break;
                case FunctionType.CoverExclusionArea:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                    {
                        Matrix4x4 exclusionMatrix = entity.CalculateWorldTransformMatrix();
                        if (Matrix4x4.Decompose(exclusionMatrix, out Vector3 exclusionScale, out Quaternion exclusionRotation, out Vector3 exclusionPosition))
                        {
                            Vector3 exclusionHalf = entity.Vectors.Has(ShortGuids.half_dimensions)
                                ? entity.Vectors.Get(ShortGuids.half_dimensions) : new Vector3(0.5f, 1f, 0.5f);
                            exclusionHalf = new Vector3(Math.Abs(exclusionHalf.X * exclusionScale.X),
                                                        Math.Abs(exclusionHalf.Y * exclusionScale.Y),
                                                        Math.Abs(exclusionHalf.Z * exclusionScale.Z));
                            // The box stands ON its transform, as NavMeshBarrier's does.
                            Vector3 exclusionCentre = exclusionPosition + Vector3.Transform(new Vector3(0f, exclusionHalf.Y, 0f), exclusionRotation);
                            lock (_coverExclusionLock)
                                CoverExclusionBoxes.Add(new CathodeLib.NavMesh.CoverBakeSettings.ExclusionBox
                                {
                                    Centre = exclusionCentre,
                                    Inverse = Quaternion.Inverse(exclusionRotation),
                                    HalfExtents = exclusionHalf,
                                });
                        }
                    }
                    break;
                case FunctionType.CoverLine:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                        AddResourceEntry(entity);
                    break;
                case FunctionType.EnvironmentMap:

                    break;
                case FunctionType.EnvironmentModelReference:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                        AddResourceEntry(entity);
                    break;
                case FunctionType.ExclusiveMaster:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                    {
                        AddResourceEntry(entity);
                        _exclusiveMasters.Add(entity);
                    }
                    break;
                case FunctionType.FogBox:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                    {
                        FOG_BOX_TYPE type = (FOG_BOX_TYPE)entity.EnumIndexes.Get(ShortGuids.GEOMETRY_TYPE); //defines the model to use
                        /* A FEATURES member is a bit INDEX, not a flag value (WS_LOCKED = 0, SPHERE = 1,
                         * BOX = 2...), so the mask is 1L << index. ORing the members themselves names
                         * entirely different features and makes WS_LOCKED = 0 a silent no-op - usually
                         * invisible, because a nonsense mask matches no shader, GetShaderFeatureMaterial
                         * returns null and the template material is kept, right by accident. */
                        long features = 0;
                        if (entity.Bools.Get(ShortGuids.BILLBOARD))
                            features |= 1L << (int)CA_FOGPLANE.FEATURES.BILLBOARD;
                        if (entity.Bools.Get(ShortGuids.LOW_RES) & !entity.Bools.Get(ShortGuids.EARLY_ALPHA))
                            features |= 1L << (int)CA_FOGPLANE.FEATURES.LOW_RES;
                        if (entity.Bools.Get(ShortGuids.EARLY_ALPHA))
                            features |= 1L << (int)CA_FOGPLANE.FEATURES.EARLY_ALPHA;
                        if (entity.Bools.Get(ShortGuids.CONVEX_GEOM))
                            features |= 1L << (int)CA_FOGPLANE.FEATURES.CONVEX_GEOM;
                        if (entity.Bools.Get(ShortGuids.START_DISTANT_CLIP))
                            features |= 1L << (int)CA_FOGPLANE.FEATURES.START_DISTANT_CLIP;
                        if (entity.Bools.Get(ShortGuids.SOFTNESS))
                            features |= 1L << (int)CA_FOGPLANE.FEATURES.SOFTNESS;
                        if (entity.Bools.Get(ShortGuids.LINEAR_HEIGHT_DENSITY))
                            features |= 1L << (int)CA_FOGPLANE.FEATURES.LINEAR_HEIGHT_DENSITY;
                        if (entity.Bools.Get(ShortGuids.FRESNEL_FALLOFF))
                            features |= 1L << (int)CA_FOGPLANE.FEATURES.FRESNEL_FALLOFF;
                        if (entity.Bools.Get(ShortGuids.DEPTH_INTERSECT_COLOUR))
                            features |= 1L << (int)CA_FOGPLANE.FEATURES.DEPTH_INTERSECT_COLOUR;

                        Resources.Resource resource = AddResourceEntry(entity);

                        Movers.MOVER_DESCRIPTOR mvr = new Movers.MOVER_DESCRIPTOR();
                        mvr.Transform = entity.CalculateWorldTransformMatrix();
                        List<RenderableElements.Element> reds = ((FunctionEntity)entity.Entity).GetResource(ResourceType.RENDERABLE_INSTANCE, true)?.RenderableInstance;
                        /* A fog box made in the editor has no renderable of its own (retail's carry their run on the entity),
                           and a mover with no run is never written (AddMover) - so it built to nothing at all, whatever its
                           parameters (found 5 Nov 2026: HH_START's HH_Haze had no mover). Give it what retail's have: the
                           required box or plane mesh in a CA_FOGPLANE material, from any the level already holds; the
                           feature material below then makes it the entity's own FOGBOX_ material, as for a retail one. */
                        if ((reds == null || reds.Count == 0) && _materialFactory != null)
                        {
                            Materials.Material fogTemplate = FogPlaneTemplate();
                            Models.CS2.Component.LOD.Submesh fogMesh = RequiredModels.Resolve(_level?.Models, type == FOG_BOX_TYPE.BOX
                                ? RequiredModels.Model.REQUIRED_MODEL_FOGBOX
                                : RequiredModels.Model.REQUIRED_MODEL_FOGPLANE);
                            if (fogTemplate != null && fogMesh != null)
                                reds = _materialFactory.BuildRun(fogMesh, fogTemplate);
                            else
                                Warn(DescribeForLog(entity) + ": a FogBox with no renderable of its own, and the level has no " + (fogTemplate == null ? "CA_FOGPLANE material" : "fog mesh") + " to build one from - it will not draw");
                        }
                        reds = ApplyShaderFeatureMaterial(reds, entity, features);
                        //PLANE and BOX are two different meshes, not two ways of drawing one
                        reds = UseRequiredModel(reds, type == FOG_BOX_TYPE.BOX
                            ? RequiredModels.Model.REQUIRED_MODEL_FOGBOX
                            : RequiredModels.Model.REQUIRED_MODEL_FOGPLANE);
                        GiveFogEntityItsRun((FunctionEntity)entity.Entity, reds);
                        if (reds != null && reds.Count > 0 && reds[0].Material != null && reds[0].Material.Shader != null)
                        {
                            switch (reds[0].Material.Shader.Ubershader)
                            {
                                case SHADER_LIST.CA_FOGPLANE:
                                    FOGPLANE_GPU_CONSTANTS gpuConstants = new FOGPLANE_GPU_CONSTANTS();
                                    gpuConstants.StartDistanceFadeScalar = entity.Bools.Get(ShortGuids.START_DISTANT_CLIP) ? entity.Floats.Get(ShortGuids.START_DISTANCE_FADE) : 0.0f;
                                    gpuConstants.DistanceFadeScalar = entity.Floats.Get(ShortGuids.DISTANCE_FADE) + 1.192092896e-07F;
                                    gpuConstants.AngleFadeScalar = entity.Floats.Get(ShortGuids.ANGLE_FADE);
                                    gpuConstants.FresnelPowerScalar = entity.Floats.Get(ShortGuids.FRESNEL_POWER);
                                    gpuConstants.HeightMaxDensityScalar = entity.Floats.Get(ShortGuids.HEIGHT_MAX_DENSITY);
                                    gpuConstants.ThicknessScalar = entity.Floats.Get(ShortGuids.THICKNESS);
                                    gpuConstants.ColourTint = entity.Vectors.Get(ShortGuids.COLOUR_TINT) / 255.0f;
                                    mvr.GPUConstants.SetAs<FOGPLANE_GPU_CONSTANTS>(gpuConstants);
                                    break;
                            }
                        }
                        mvr.RenderableElements = reds;
                        mvr.Resource = resource;
                        mvr.Entity = entity.Handle;
                        //Retail FogBox movers always seem to have NO_CAST_SHADOWS
                        mvr.CullFlags |= Movers.CullFlag.NO_CAST_SHADOWS;
                        ApplyMoverZones(mvr, entity);
                        mvr.LightingMasterID = entity.LightingMaster;
                        AddMover(entity, mvr, isTemplate);
                    }
                    break;
                case FunctionType.FogPlane:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                    {
                        // i think this might actually be set on the entity connected to fog_plane_resource ??

                        Movers.MOVER_DESCRIPTOR mvr = new Movers.MOVER_DESCRIPTOR();
                        mvr.Transform = entity.CalculateWorldTransformMatrix();
                        List<RenderableElements.Element> reds = ((FunctionEntity)entity.Entity).GetResource(ResourceType.RENDERABLE_INSTANCE, true)?.RenderableInstance;
                        if (reds != null && reds.Count > 0 && reds[0].Material != null && reds[0].Material.Shader != null)
                        {
                            switch (reds[0].Material.Shader.Ubershader)
                            {
                                case SHADER_LIST.CA_FOGPLANE:
                                    FOGPLANE_GPU_CONSTANTS gpuConstants = new FOGPLANE_GPU_CONSTANTS();
                                    gpuConstants.StartDistanceFadeScalar = entity.Floats.Get(ShortGuids.start_distance_fade_scalar);
                                    gpuConstants.DistanceFadeScalar = entity.Floats.Get(ShortGuids.distance_fade_scalar) + 1.192092896e-07F;
                                    gpuConstants.AngleFadeScalar = entity.Floats.Get(ShortGuids.angle_fade_scalar);
                                    gpuConstants.FresnelPowerScalar = entity.Floats.Get(ShortGuids.linear_height_density_fresnel_power_scalar);
                                    gpuConstants.HeightMaxDensityScalar = entity.Floats.Get(ShortGuids.linear_heigth_density_max_scalar);
                                    gpuConstants.ThicknessScalar = entity.Floats.Get(ShortGuids.thickness_scalar);
                                    gpuConstants.EdgeSoftnessScalar = entity.Floats.Get(ShortGuids.edge_softness_scalar);
                                    gpuConstants.DiffuseMap0_UvScalar = entity.Floats.Get(ShortGuids.diffuse_0_uv_scalar);
                                    gpuConstants.DiffuseMap0_SpeedScalar = entity.Floats.Get(ShortGuids.diffuse_0_speed_scalar);
                                    gpuConstants.DiffuseMap1_UvScalar = entity.Floats.Get(ShortGuids.diffuse_1_uv_scalar);
                                    gpuConstants.DiffuseMap1_SpeedScalar = entity.Floats.Get(ShortGuids.diffuse_1_speed_scalar);
                                    gpuConstants.ColourTint = entity.Vectors.Get(ShortGuids.tint) / 255.0f;
                                    mvr.GPUConstants.SetAs<FOGPLANE_GPU_CONSTANTS>(gpuConstants);
                                    break;
                            }
                        }
                        mvr.RenderableElements = reds;
                        mvr.Entity = entity.Handle;
                        ApplyMoverZones(mvr, entity);
                        mvr.LightingMasterID = entity.LightingMaster;
                        AddMover(entity, mvr, isTemplate);
                    }
                    break;
                case FunctionType.FogSphere:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                    {
                        long features = 0;
                        if (entity.Bools.Get(ShortGuids.EXPONENTIAL_DENSITY))
                            features |= 1L << (int)CA_FOGSPHERE.FEATURES.EXPONENTIAL_DENSITY;
                        if (entity.Bools.Get(ShortGuids.SCENE_DEPENDANT_DENSITY))
                            features |= 1L << (int)CA_FOGSPHERE.FEATURES.SCENE_DEPENDANT_DENSITY;
                        if (entity.Bools.Get(ShortGuids.FRESNEL_TERM))
                            features |= 1L << (int)CA_FOGSPHERE.FEATURES.FRESNEL_TERM;
                        if (entity.Bools.Get(ShortGuids.SOFTNESS))
                            features |= 1L << (int)CA_FOGSPHERE.FEATURES.SOFTNESS;
                        if (entity.Bools.Get(ShortGuids.LOW_RES_ALPHA) & !entity.Bools.Get(ShortGuids.EARLY_ALPHA))
                            features |= 1L << (int)CA_FOGSPHERE.FEATURES.LOW_RES_ALPHA;
                        if (entity.Bools.Get(ShortGuids.EARLY_ALPHA))
                            features |= 1L << (int)CA_FOGSPHERE.FEATURES.EARLY_ALPHA;
                        if (entity.Bools.Get(ShortGuids.BLEND_ALPHA_OVER_DISTANCE))
                            features |= 1L << (int)CA_FOGSPHERE.FEATURES.BLEND_ALPHA_OVER_DISTANCE;
                        if (entity.Bools.Get(ShortGuids.SECONDARY_BLEND_ALPHA_OVER_DISTANCE))
                            features |= 1L << (int)CA_FOGSPHERE.FEATURES.SECONDARY_BLEND_ALPHA_OVER_DISTANCE;
                        if (entity.Bools.Get(ShortGuids.CONVEX_GEOM))
                            features |= 1L << (int)CA_FOGSPHERE.FEATURES.CONVEX_GEOM;
                        if (entity.Bools.Get(ShortGuids.ALPHA_LIGHTING))
                        {
                            features |= 1L << (int)CA_FOGSPHERE.FEATURES.ALPHA_LIGHTING;
                            if (entity.Bools.Get(ShortGuids.DYNAMIC_ALPHA_LIGHTING))
                                features |= 1L << (int)CA_FOGSPHERE.FEATURES.DYNAMIC_ALPHA_LIGHTING;
                        }
                        if (entity.Bools.Get(ShortGuids.DEPTH_INTERSECT_COLOUR))
                            features |= 1L << (int)CA_FOGSPHERE.FEATURES.DEPTH_INTERSECT_COLOUR;
                        if (entity.Bools.Get(ShortGuids.NO_CLIP))
                            features |= 1L << (int)CA_FOGSPHERE.FEATURES.NO_CLIP;

                        //exit if template init mode

                        Resources.Resource resource = AddResourceEntry(entity);

                        Movers.MOVER_DESCRIPTOR mvr = new Movers.MOVER_DESCRIPTOR();
                        mvr.Transform = entity.CalculateWorldTransformMatrix();
                        List<RenderableElements.Element> reds = ((FunctionEntity)entity.Entity).GetResource(ResourceType.RENDERABLE_INSTANCE, true)?.RenderableInstance;
                        /* As for FogBox above: a fog sphere made in the editor has no renderable of its own, so it built to no
                           mover at all. Give it the required sphere mesh in a CA_FOGSPHERE material the level holds (every
                           level has Required_Assets' pistol barrel glow); the feature material below makes it its own. */
                        if ((reds == null || reds.Count == 0) && _materialFactory != null)
                        {
                            Materials.Material sphereTemplate = FogSphereTemplate();
                            Models.CS2.Component.LOD.Submesh sphereMesh = RequiredModels.Resolve(_level?.Models, RequiredModels.Model.REQUIRED_MODEL_FOGSPHERE);
                            if (sphereTemplate != null && sphereMesh != null)
                                reds = _materialFactory.BuildRun(sphereMesh, sphereTemplate);
                            else
                                Warn(DescribeForLog(entity) + ": a FogSphere with no renderable of its own, and the level has no " + (sphereTemplate == null ? "CA_FOGSPHERE material" : "fog sphere mesh") + " to build one from - it will not draw");
                        }
                        reds = ApplyShaderFeatureMaterial(reds, entity, features);
                        reds = UseRequiredModel(reds, RequiredModels.Model.REQUIRED_MODEL_FOGSPHERE);
                        GiveFogEntityItsRun((FunctionEntity)entity.Entity, reds);
                        if (reds != null && reds.Count > 0 && reds[0].Material != null && reds[0].Material.Shader != null)
                        {
                            switch (reds[0].Material.Shader.Ubershader)
                            {
                                case SHADER_LIST.CA_FOGSPHERE:
                                    FOGSPHERE_GPU_CONSTANTS gpuConstants = new FOGSPHERE_GPU_CONSTANTS();
                                    gpuConstants.ColourTint = entity.Vectors.Get(ShortGuids.COLOUR_TINT) / 255.0f;
                                    gpuConstants.Intensity = entity.Floats.Get(ShortGuids.INTENSITY);
                                    gpuConstants.Opacity = entity.Floats.Get(ShortGuids.OPACITY);
                                    gpuConstants.Density = entity.Floats.Get(ShortGuids.DENSITY);
                                    gpuConstants.FresnelPower = entity.Floats.Get(ShortGuids.FRESNEL_POWER);
                                    gpuConstants.SoftnessEdge = entity.Floats.Get(ShortGuids.SOFTNESS_EDGE);
                                    gpuConstants.FarBlendDistance = entity.Floats.Get(ShortGuids.FAR_BLEND_DISTANCE);
                                    gpuConstants.NearBlendDistance = entity.Floats.Get(ShortGuids.NEAR_BLEND_DISTANCE);
                                    gpuConstants.SecondaryFarBlendDistance = entity.Floats.Get(ShortGuids.SECONDARY_FAR_BLEND_DISTANCE);
                                    gpuConstants.SecondaryNearBlendDistance = entity.Floats.Get(ShortGuids.SECONDARY_NEAR_BLEND_DISTANCE);
                                    gpuConstants.Radius = entity.Floats.Get(ShortGuids.radius);
                                    gpuConstants.DepthIntersectionColour = entity.Vectors.Get(ShortGuids.DEPTH_INTERSECT_COLOUR_VALUE) / 255.0f;
                                    gpuConstants.DepthIntersectionAlpha = entity.Floats.Get(ShortGuids.DEPTH_INTERSECT_ALPHA_VALUE);
                                    gpuConstants.DepthIntersectionRange = entity.Floats.Get(ShortGuids.DEPTH_INTERSECT_RANGE); 
                                    mvr.GPUConstants.SetAs<FOGSPHERE_GPU_CONSTANTS>(gpuConstants); 
                                    break;
                            }
                        }
                        mvr.RenderableElements = reds;
                        mvr.Resource = resource;
                        mvr.Entity = entity.Handle;
                        ApplyMoverZones(mvr, entity);
                        mvr.LightingMasterID = entity.LightingMaster;
                        AddMover(entity, mvr, isTemplate);
                    }
                    break;
                case FunctionType.JOB_Assault:

                    break;
                case FunctionType.JOB_SpottingPosition:

                    break;
                case FunctionType.LightingMaster:

                    break;
                case FunctionType.LightReference:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                    {
                        Resources.Resource resource = AddResourceEntry(entity);

                        Movers.MOVER_DESCRIPTOR mvr = new Movers.MOVER_DESCRIPTOR();
                        mvr.Transform = entity.CalculateWorldTransformMatrix();
                        DEFERRED_PARAMS cpuConstants = new DEFERRED_PARAMS();
                        cpuConstants.Visibility = 1.0f;
                        cpuConstants.FlareIntensityScale = entity.Floats.Get(ShortGuids.flare_intensity_scale);
                        cpuConstants.RadiosityFraction = entity.Floats.Get(ShortGuids.radiosity_multiplier);
                        cpuConstants.Type = ((LIGHT_TYPE)entity.EnumIndexes.Get(ShortGuids.type)).AsLightType();
                        cpuConstants.ShadowPriorityOffset = (byte)entity.Integers.Get(ShortGuids.shadow_priority);
                        cpuConstants.SlopeScaleDepthBias = (byte)entity.Integers.Get(ShortGuids.slope_scale_depth_bias);
                        if (entity.Floats.Get(ShortGuids.diffuse_bias) > 1.0f)
                            cpuConstants.Features |= LightFeature.DiffuseBias;
                        if (entity.Bools.Get(ShortGuids.is_flash_light))
                            cpuConstants.Features |= LightFeature.Flashlight;
                        if (entity.Bools.Get(ShortGuids.has_lens_flare))
                            cpuConstants.Features |= LightFeature.LensFlare;
                        if (entity.Bools.Get(ShortGuids.has_noclip))
                            cpuConstants.Features |= LightFeature.NoClip;
                        if (entity.Bools.Get(ShortGuids.physical_attenuation))
                            cpuConstants.Features |= LightFeature.PhysicalAttenuation;
                        if (entity.Bools.Get(ShortGuids.horizontal_gobo_flip))
                            cpuConstants.Features |= LightFeature.HorizontalGoboFlip;
                        // Reading the entity's own value ahead of its links was tried here and is wrong:
                        // every light that disagreed with retail has is_specular driven by a
                        // PlatformConstantBool, and retail follows the link in BOTH directions.
                        if (entity.Bools.Get(ShortGuids.is_specular))
                            cpuConstants.Features |= LightFeature.Specular;
                        if (entity.Bools.Get(ShortGuids.no_alphalight))
                            cpuConstants.Features |= LightFeature.NoAlphaLight;
                        if (entity.Bools.Get(ShortGuids.volume) && cpuConstants.Type == LightType.Spot)
                            cpuConstants.Features |= LightFeature.Volume;
                        string goboTexture = entity.Strings.Get(ShortGuids.gobo_texture);
                        if (!string.IsNullOrEmpty(goboTexture) && cpuConstants.Type == LightType.Spot)
                            cpuConstants.Features |= LightFeature.Gobo;
                        if (entity.Bools.Get(ShortGuids.cast_shadow) && cpuConstants.Type == LightType.Spot)
                            cpuConstants.Features |= LightFeature.Shadow;
                        if (entity.Bools.Get(ShortGuids.is_square_light) && cpuConstants.Type == LightType.Spot)
                            cpuConstants.Features |= LightFeature.SquareLight;
                        if (entity.Bools.Get(ShortGuids.distance_mip_selection_gobo) && cpuConstants.Type == LightType.Spot)
                            cpuConstants.Features |= LightFeature.DistanceMipSelectionGobo;
                        float areaLightRadius = entity.Floats.Get(ShortGuids.area_light_radius);
                        if (areaLightRadius > 0.0001f)
                            cpuConstants.Features |= LightFeature.AreaLight;
                        float diffuseSoftness = entity.Floats.Get(ShortGuids.diffuse_softness);
                        if (diffuseSoftness > 0.0001f)
                            cpuConstants.Features |= LightFeature.SoftDiffuse;
                        cpuConstants.LightFadeType = (LightFadeType)(LIGHT_FADE_TYPE)entity.EnumIndexes.Get(ShortGuids.fade_type);
                        cpuConstants.FlareOccluderRadius = entity.Floats.Get(ShortGuids.flare_occluder_radius);
                        cpuConstants.FlareSpotOffset = entity.Floats.Get(ShortGuids.flare_spot_offset);
                        cpuConstants.DepthBias = entity.Floats.Get(ShortGuids.depth_bias);
                        // The material comes from these same resolved parameters, and is settled before
                        // the constants are written because the factory can drop the GOBO feature when the
                        // named texture is not packed with the level - a light material's flags equal its
                        // mover's DEFERRED_PARAMS in retail, so the two must never part company.
                        Materials.Material lightMaterial = _materialFactory?.GetLightMaterial(
                            cpuConstants.Type, cpuConstants.Features, goboTexture, DescribeForLog(entity));
                        if (lightMaterial?.OfflineLightFeatures != null)
                            cpuConstants.Features = (LightFeature)((lightMaterial.OfflineLightFeatures.Value >> 8) & 0xFFFF);
                        mvr.RenderConstants.SetAs<DEFERRED_PARAMS>(cpuConstants);
                        DEFERRED_GPU_CONSTANTS gpuConstants = new DEFERRED_GPU_CONSTANTS();
                        float endAttenuation = Math.Max(entity.Floats.Get(ShortGuids.end_attenuation), 0.00001f);
                        float startAttenuation = entity.Floats.Get(ShortGuids.start_attenuation);
                        startAttenuation = Math.Min(startAttenuation, endAttenuation - 0.05f);
                        gpuConstants.AttenuationBegin = Math.Max(startAttenuation, 0.00001f);
                        gpuConstants.AttenuationEnd = endAttenuation;
                        Vector3 colour = entity.Vectors.Get(ShortGuids.colour);
                        float intensity = ResolveLightIntensityMultiplier(entity);
                        Vector3 linearColour = Math.Max(0.0f, intensity) * new Vector3((float)MathsUtils.sRGBToLinear(colour.X / 255.0f), (float)MathsUtils.sRGBToLinear(colour.Y / 255.0f), (float)MathsUtils.sRGBToLinear(colour.Z / 255.0f));
                        if (cpuConstants.Features.HasFlag(LightFeature.PhysicalAttenuation))
                        {
                            gpuConstants.AttenuationDefocus = entity.Floats.Get(ShortGuids.defocus_attenuation);
                            gpuConstants.Colour = linearColour;
                            gpuConstants.VolumeColour = linearColour;
                        }
                        else
                        {
                            float attenRange = Math.Max(gpuConstants.AttenuationEnd - gpuConstants.AttenuationBegin, 0.0f);
                            float attenRangeOver5 = attenRange / 5.0f;
                            gpuConstants.AttenuationDefocus = attenRangeOver5 * attenRangeOver5;
                            gpuConstants.Colour = linearColour * gpuConstants.AttenuationDefocus;
                            gpuConstants.VolumeColour = gpuConstants.Colour;
                        }
                        if (cpuConstants.Features.HasFlag(LightFeature.Volume))
                        {
                            Vector3 volumeColourFactor = entity.Vectors.Get(ShortGuids.volume_colour_factor);
                            gpuConstants.VolumeColour *= new Vector3((float)MathsUtils.sRGBToLinear(volumeColourFactor.X / 255.0f), (float)MathsUtils.sRGBToLinear(volumeColourFactor.Y / 255.0f), (float)MathsUtils.sRGBToLinear(volumeColourFactor.Z / 255.0f));
                        }
                        gpuConstants.NearDist = Math.Min(entity.Floats.Get(ShortGuids.near_dist), gpuConstants.AttenuationEnd - 0.00001f);
                        gpuConstants.Softness = diffuseSoftness;
                        gpuConstants.DiffuseBias = entity.Floats.Get(ShortGuids.diffuse_bias);
                        gpuConstants.GlossinessScale = Math.Max(0.0f, Math.Min(1.0f, entity.Floats.Get(ShortGuids.glossiness_scale)));
                        if (cpuConstants.Type == LightType.Strip)
                        {
                            gpuConstants.OuterAngle = entity.Floats.Get(ShortGuids.strip_length) * 0.5f;
                            gpuConstants.InnerAngle = (float)Math.Min(Math.Min(Math.Max(Math.Cos(MathsUtils.Deg2Rad(entity.Floats.Get(ShortGuids.inner_cone_angle)) / 2.0f), 0.0f), 1.0f), 0.999f);
                        }
                        else
                        {
                            gpuConstants.OuterAngle = (float)Math.Min(Math.Min(Math.Max(Math.Cos(MathsUtils.Deg2Rad(entity.Floats.Get(ShortGuids.outer_cone_angle)) / 2.0f), 0.0f), 1.0f), 0.999f);
                            gpuConstants.InnerAngle = (float)Math.Min(Math.Min(Math.Max(Math.Cos(MathsUtils.Deg2Rad(entity.Floats.Get(ShortGuids.inner_cone_angle)) / 2.0f), 0.0f), 1.0f), 0.999f);
                            if (!cpuConstants.Features.HasFlag(LightFeature.SquareLight))
                            {
                                gpuConstants.InnerAngle = Math.Min(Math.Max(gpuConstants.OuterAngle + 0.01f, gpuConstants.InnerAngle), 0.999f);
                            }
                            else
                            {
                                gpuConstants.InnerAngle = Math.Min(gpuConstants.OuterAngle + 0.01f, 0.999f);
                            }
                        }
                        gpuConstants.ArealightRadius = areaLightRadius;
                        gpuConstants.NearDistShadowOffset = entity.Floats.Get(ShortGuids.near_dist_shadow_offset);
                        gpuConstants.AspectRatio = cpuConstants.Features.HasFlag(LightFeature.SquareLight) ? Math.Max(entity.Floats.Get(ShortGuids.aspect_ratio), 0.001f) : 1.0f;
                        gpuConstants.VolumeDensity = entity.Floats.Get(ShortGuids.volume_density);
                        float volumeEndAttenuation = entity.Floats.Get(ShortGuids.volume_end_attenuation);
                        gpuConstants.VolumeAttenuationEnd = volumeEndAttenuation > 0.0f ? volumeEndAttenuation : entity.Floats.Get(ShortGuids.end_attenuation);
                        mvr.GPUConstants.SetAs<DEFERRED_GPU_CONSTANTS>(gpuConstants);
                        // The renderable run belongs to the COMPOSITE, so every instance of a light prefab
                        // shares one material - but the features above and the gobo are per-instance,
                        // freely rewritten by aliases anywhere up the tree. Give the instance the material
                        // its own resolved parameters call for, which is what retail ships.
                        FunctionEntity lightEntity = (FunctionEntity)entity.Entity;
                        List<RenderableElements.Element> lightReds;
                        lock (lightEntity)
                            lightReds = lightEntity.GetResource(ResourceType.RENDERABLE_INSTANCE, true)?.RenderableInstance;
                        mvr.RenderableElements = _materialFactory != null
                            ? _materialFactory.ApplyMaterial(lightReds, lightMaterial)
                            : lightReds;
                        /* A light made in the editor has no renderable of its own - nothing gives a new LightReference a
                           RENDERABLE_INSTANCE, whichever way it is made - and a mover with no run is never written
                           (AddMover), so the build made no light for it at all, whatever cast_shadow said (issue 741).
                           Its run is what retail's are: the deferred volume for its type, in the material its own
                           parameters called for - built the way a projective decal's is. */
                        if ((lightReds == null || lightReds.Count == 0) && _materialFactory != null && lightMaterial != null)
                        {
                            Models.CS2.Component.LOD.Submesh volume = RequiredModels.Resolve(_level?.Models, RequiredModels.ForLight(cpuConstants.Type));
                            if (volume != null)
                                mvr.RenderableElements = _materialFactory.BuildRun(volume, lightMaterial) ?? mvr.RenderableElements;
                        }
                        //The deferred volume is per light TYPE - retail partitions point/spot/strip
                        //across the three proxy meshes with no overlap in 41,376 light movers.
                        mvr.RenderableElements = UseRequiredModel(mvr.RenderableElements, RequiredModels.ForLight(cpuConstants.Type));
                        /* ...and the entity is given that run as its own RENDERABLE_INSTANCE, which is what tells the game the light
                           is the mover above. Without one the game makes a light of its own for the entity at runtime as well, so
                           every editor-made light was drawn TWICE in game (light.list: mover=N and mover=-1 at the same place) - twice
                           the light, and a shadowed one spent two of the frame's shadow maps. Retail lights carry the run as an
                           entity resource (one RENDERABLE_INSTANCE), and a retail light copied into a level is drawn once. Instancing
                           runs before the level saves, so the commands written with these movers carry it; the next build finds it
                           in lightReds and only re-applies the material. */
                        if ((lightReds == null || lightReds.Count == 0) && mvr.RenderableElements != null && mvr.RenderableElements.Count > 0)
                        {
                            lock (lightEntity)
                            {
                                ResourceReference lightRun = lightEntity.AddResource(ResourceType.RENDERABLE_INSTANCE);
                                if (lightRun.RenderableInstance == null || lightRun.RenderableInstance.Count == 0)
                                    lightRun.RenderableInstance = mvr.RenderableElements;
                            }
                        }
                        mvr.Resource = resource;
                        if (entity.Bools.Get(ShortGuids.include_in_planar_reflections))
                            mvr.CullFlags |= Movers.CullFlag.INCLUDE_IN_REFLECTIVE;
                        else if (entity.ParentCompositeInstanceEntity != null && entity.ParentCompositeInstanceEntity.Bools.Get(ShortGuids.include_in_planar_reflections))
                            mvr.CullFlags |= Movers.CullFlag.INCLUDE_IN_REFLECTIVE;
                        mvr.Entity = entity.Handle;
                        ApplyMoverZones(mvr, entity);
                        mvr.LightingMasterID = entity.LightingMaster;
                        AddMover(entity, mvr, isTemplate);
                    }
                    break;
                case FunctionType.ModelReference:
                    {
                        Resources.Resource resource = null;
                        if (!isDeleted && !isRequiredAssets)
                        {
                            Parameter p = function.GetParameter("resource");
                            if (p?.content != null && p.content.dataType == DataType.RESOURCE)
                            {
                                cResource r = (cResource)p.content;
                                if (r.value.Count != 0)
                                {
                                    resource = AddResourceEntry(entity);
                                }
                            }
                        }

                        //Handle remapping the materials using the 'mapping' parameter.
                        MaterialMappings.MaterialMapping mapping = null;
                        List<RenderableElements.Element> reds = null;
                        if (!(isDeleted || isRequiredAssets) || resource != null)
                        {
                            reds = ResolveModelRun(entity, out mapping);
                        }

                        if (!(isDeleted || isRequiredAssets))
                        {
                            bool deleteStandard = deleteStandardCollision || (entity.Bools.Has(ShortGuids.delete_standard_collision) && entity.Bools.Get(ShortGuids.delete_standard_collision));
                            bool deleteBallistic = deleteBallisticCollision || (entity.Bools.Has(ShortGuids.delete_ballistic_collision) && entity.Bools.Get(ShortGuids.delete_ballistic_collision));

                            CollisionMaps.COLLISION_MAPPING template = ((FunctionEntity)entity.Entity).GetResource(ResourceType.COLLISION_MAPPING, true)?.CollisionMapping;
                            if (template != null)
                            {
                                //REQUIRED_ASSETS composites keep GHOSTED (seems odd?)
                                bool forceGhosted = isTemplate;
                                string compositeName = entity.Composite?.name?.Replace('/', '\\') ?? string.Empty;
                                if (compositeName.StartsWith("Required_Assets\\", StringComparison.OrdinalIgnoreCase))
                                    forceGhosted = true;

                                /* What the delete_*_collision flags do to the row, measured against TECH_HUB's shipped
                                 * COLLISION.MAP row by row:
                                 *  - both deleted AND the placement sets disable_collision: retail still writes a row -
                                 *    a ghosted SHELL with no storage type, no Havok instance and no proxy. It is the
                                 *    handle the runtime needs for collision that starts off and is switched on later:
                                 *    the lockdown shutter (a physics door) is placed exactly so, and without its shell rows
                                 *    'hide' had nothing to ghost and the door's body stayed solid after the script lowered
                                 *    it. Both deleted WITHOUT disable_collision (every door's LockStatus_Lights buttons,
                                 *    282 rows on TECH_HUB) gets no row at all, as before.
                                 *  - both deleted under a template / Required_Assets: the ghosted-with-instance row as before.
                                 *  - standard deleted alone: the standard (WORLD) collider is gone outright - no row, and
                                 *    the ballistic rows stay. Emitting it anyway put a solid box through every door brace
                                 *    and cut the navmesh at the doorway. */
                                bool emit = true, shell = false;
                                if (deleteStandard && deleteBallistic)
                                {
                                    if (!forceGhosted)
                                    {
                                        InstancedEntity opener = entity.ThisCompositeInstance?.Opener;
                                        bool disableCollision = entity.Bools.Get(ShortGuids.disable_collision) || (opener != null && opener.Bools.Get(ShortGuids.disable_collision));
                                        if (disableCollision)
                                            shell = true;
                                        else
                                            emit = false;
                                    }
                                    else
                                    {
                                        //Ghosted shell only — do not set BALLISTIC_ONLY|STANDARD_ONLY.
                                        deleteStandard = false;
                                        deleteBallistic = false;
                                    }
                                }

                                CollisionMaps.CollisionFlags flags;
                                if (shell)
                                {
                                    flags = CollisionMaps.CollisionFlags.FIXED | CollisionMaps.CollisionFlags.PREBUILT |
                                            CollisionMaps.CollisionFlags.GHOSTED | CollisionMaps.CollisionFlags.PRE_GHOSTED |
                                            CollisionMaps.CollisionFlags.FROZEN | CollisionMaps.CollisionFlags.PRE_FROZEN;
                                }
                                else
                                {
                                    flags = BuildInstanceCollisionFlags(entity, deleteBallistic, forceGhosted, template.Material);
                                    /* The template row is retail's own row for this mesh and it carries the STORAGE
                                     * class (WORLD 0x40 / BALLISTIC 0x80) even though its type nibble is zero, so it
                                     * is authoritative where the material-name bodge above is not. CHALLENGEMAP3's
                                     * reception floor (Floor_Reception_B / Collision01_COL) has the physics material
                                     * 'MATERIAL #13', which the bodge read as BALLISTICS on the primary host, while
                                     * its template says WORLD and retail's row says STANDARD|WORLD - so the nav soup
                                     * never saw the floor and the level lost 7% of its navmesh. Same for eight
                                     * 'MATERIAL #7884' beds on CHALLENGEMAP7 and the 'PolyFillerCollision' NavAssist
                                     * floors on BSP_LV426_Pt01. The material name still refines a WORLD row into
                                     * TRANSPARENT (WindowCollision) or SOUND (AudioCollision). */
                                    CollisionMaps.CollisionFlags templateStorage = template.Flags & CollisionMaps.CollisionFlags.STORAGE_TYPE_MASK;
                                    if (templateStorage != 0 && templateStorage != (flags & CollisionMaps.CollisionFlags.STORAGE_TYPE_MASK))
                                    {
                                        CollisionMaps.CollisionType bodgeType = (CollisionMaps.CollisionType)((uint)flags & (uint)CollisionMaps.CollisionFlags.COLLISION_TYPE_MASK);
                                        flags &= ~(CollisionMaps.CollisionFlags.COLLISION_TYPE_MASK | CollisionMaps.CollisionFlags.STORAGE_TYPE_MASK);
                                        flags |= templateStorage;
                                        if ((templateStorage & CollisionMaps.CollisionFlags.WORLD) != 0)
                                            flags |= (CollisionMaps.CollisionFlags)(bodgeType == CollisionMaps.CollisionType.TRANSPARENT || bodgeType == CollisionMaps.CollisionType.SOUND
                                                ? bodgeType
                                                : template.Material?.Name != null && template.Material.Name.IndexOf("PLAYERONLY", StringComparison.OrdinalIgnoreCase) >= 0
                                                    ? CollisionMaps.CollisionType.PLAYER_ONLY   // retail: 'PLAYERONLYCOL', 'PLAYERONLY_COLLISION'
                                                    : CollisionMaps.CollisionType.STANDARD);
                                        else if ((templateStorage & CollisionMaps.CollisionFlags.BALLISTIC) != 0)
                                            flags |= (CollisionMaps.CollisionFlags)CollisionMaps.CollisionType.BALLISTICS;
                                        else
                                            flags |= (CollisionMaps.CollisionFlags)bodgeType;
                                        System.Threading.Interlocked.Increment(ref _collisionTypeCarried);
                                    }
                                    /* No retail row has both storage bits. The game picks the host a row's instance lives on
                                     * from flags & 0xE0 (0x40 world, 0x80 ballistic, 0x20 landscape), so 0xC0 picks none: the
                                     * engine cannot hide, move or refilter the instance, and the ballistic half asked for never
                                     * existed - the instance goes on the world host with layer 3 either way (HostFor reads the
                                     * WORLD bit, the layer the type), and the zone, footstep and camera-zone rays (layer 22)
                                     * never hit it. That is what an editor's "WORLD + BALLISTIC" template (OpenCAGE's default for
                                     * new collision before Nov 2026) built. Retail makes such a surface as two entities: a WORLD
                                     * row and a BALLISTIC row on another entity with its own proxy (OpenCAGE's CollisionPairs).
                                     * One entity never gets two rows, so this one is written as the WORLD row it was built as,
                                     * and it is reported: re-running set_collision on the entity (or setting its proxy again in
                                     * the Resources dialog) gives it the ballistic half. */
                                    if ((flags & CollisionMaps.CollisionFlags.STORAGE_TYPE_MASK) == (CollisionMaps.CollisionFlags.WORLD | CollisionMaps.CollisionFlags.BALLISTIC))
                                    {
                                        flags &= ~CollisionMaps.CollisionFlags.BALLISTIC;
                                        CollisionMaps.CollisionType worldType = (CollisionMaps.CollisionType)((uint)flags & (uint)CollisionMaps.CollisionFlags.COLLISION_TYPE_MASK);
                                        if (worldType == CollisionMaps.CollisionType.EVERYTHING || worldType == CollisionMaps.CollisionType.BALLISTICS)
                                            flags = (flags & ~CollisionMaps.CollisionFlags.COLLISION_TYPE_MASK) | (CollisionMaps.CollisionFlags)CollisionMaps.CollisionType.STANDARD;
                                        if (template.CollisionProxy != null)
                                            NoteWorldOnly(entity);
                                    }
                                    if (deleteStandard && (flags & CollisionMaps.CollisionFlags.WORLD) != 0)
                                        emit = false;
                                }

                                if (emit)
                                {
                                    CollisionMaps.COLLISION_MAPPING newMap = new CollisionMaps.COLLISION_MAPPING()
                                    {
                                        Flags = flags,
                                        CollisionProxy = shell ? null : template.CollisionProxy,
                                        CollisionInstance = shell ? null : AllocateHavokCompoundInstance(entity, template.CollisionProxy, flags),
                                        //Retail keys a placed row by the entity's resource id, not the template row's: the game finds a
                                        //physics body's collision by it (the body's name), and the two can differ
                                        ResourceGUID = GetResourceID(entity),
                                        Entity = entity.Handle,
                                        Material = template.Material, // note - this is a physics material, not the renderable one. it's only stored in the template collision mapping!
                                        MaterialMapping = mapping, //todo - if this has no renderable maybe we discard the remapping? i guess it doesn't matter.
                                        ZoneID = ResolveCollisionZoneId(entity)
                                    };

                                    lock (_collisionMapsLock)
                                    {
                                        _level.CollisionMaps.Entries.Add(newMap);
                                    }
                                }
                            }
                        }

                        if (resource != null)
                        {
                            Movers.MOVER_DESCRIPTOR mvr = new Movers.MOVER_DESCRIPTOR();
                            mvr.Transform = entity.CalculateWorldTransformMatrix();
                            if (reds != null && reds.Count > 0 && reds[0].Material != null && reds[0].Material.Shader != null)
                            {
                                switch (reds[0].Material.Shader.Ubershader)
                                {
                                    case SHADER_LIST.CA_ENVIRONMENT:
                                        {
                                            ENVIRONMENT_GPU_CONSTANTS gpuConstants = new ENVIRONMENT_GPU_CONSTANTS();
                                            Vector3 vertColourScale = entity.Vectors.Get(ShortGuids.vertex_colour_scale);
                                            gpuConstants.VertexColourScalars = new Vector4(vertColourScale.X, vertColourScale.Y, vertColourScale.Z, entity.Floats.Get(ShortGuids.vertex_opacity_scale));
                                            Vector3 diffColourScale = entity.Vectors.Get(ShortGuids.diffuse_colour_scale) / 255.0f;
                                            gpuConstants.DiffuseColourScalars = new Vector4(diffColourScale.X, diffColourScale.Y, diffColourScale.Z, entity.Floats.Get(ShortGuids.diffuse_opacity_scale));
                                            gpuConstants.AlphaBlendNoisePowerScale = entity.Floats.Get(ShortGuids.alpha_blend_noise_power_scale);
                                            gpuConstants.AlphaBlendNoiseUvScale = entity.Floats.Get(ShortGuids.alpha_blend_noise_uv_scale);
                                            gpuConstants.AlphaBlendNoiseUvOffset = new Vector2(entity.Floats.Get(ShortGuids.alpha_blend_noise_uv_offset_X), entity.Floats.Get(ShortGuids.alpha_blend_noise_uv_offset_Y));
                                            gpuConstants.DirtMultiplyBlendSpecPowerScale = entity.Floats.Get(ShortGuids.dirt_multiply_blend_spec_power_scale);
                                            gpuConstants.DirtMapUvScale = entity.Floats.Get(ShortGuids.dirt_map_uv_scale);
                                            mvr.GPUConstants.SetAs<ENVIRONMENT_GPU_CONSTANTS>(gpuConstants);
                                        }
                                        break;
                                    case SHADER_LIST.CA_LIGHT_DECAL:
                                        {
                                            LIGHTDECAL_GPU_CONSTANTS gpuConstants = new LIGHTDECAL_GPU_CONSTANTS();
                                            Vector3 tint = entity.Vectors.Get(ShortGuids.lightdecal_tint) / 255.0f;
                                            float intensity = entity.Floats.Get(ShortGuids.lightdecal_intensity);
                                            gpuConstants.LightdecalIntensity = new Vector3((float)MathsUtils.sRGBToLinear(tint.X), (float)MathsUtils.sRGBToLinear(tint.Y), (float)MathsUtils.sRGBToLinear(tint.Z)) * intensity;
                                            mvr.GPUConstants.SetAs<LIGHTDECAL_GPU_CONSTANTS>(gpuConstants);
                                        }
                                        break;
                                }
                            }
                            mvr.RenderableElements = reds;
                            mvr.Resource = resource;
                            if (entity.Bools.Get(ShortGuids.disable_size_culling))
                                mvr.CullFlags |= Movers.CullFlag.NO_SIZE_CULLING;
                            if (!entity.Bools.Get(ShortGuids.cast_shadows))
                                mvr.CullFlags |= Movers.CullFlag.NO_CAST_SHADOWS;
                            if (!entity.Bools.Get(ShortGuids.cast_shadows_in_torch))
                                mvr.CullFlags |= Movers.CullFlag.NO_CAST_TORCH_SHADOW;
                            if (entity.Bools.Get(ShortGuids.include_in_planar_reflections))
                                mvr.CullFlags |= Movers.CullFlag.INCLUDE_IN_REFLECTIVE;
                            else if (entity.ParentCompositeInstanceEntity != null && entity.ParentCompositeInstanceEntity.Bools.Get(ShortGuids.include_in_planar_reflections))
                                mvr.CullFlags |= Movers.CullFlag.INCLUDE_IN_REFLECTIVE;
                            mvr.Entity = entity.Handle;
                            //Every mover keeps the map that claimed it: retail's row for a renderable
                            //environment instance carries the claiming map's index whether or not its
                            //material samples a cubemap (453 such rows over six levels were written -1
                            //while this was gated on the material, issue 696). Whether a mover gets a
                            //row at all is Movers' call.
                            mvr.EnvironmentMap = entity.EnvironmentMap;
                            mvr.EmissiveTint = entity.Vectors.Get(ShortGuids.emissive_tint);
                            if (entity.Bools.Get(ShortGuids.replace_intensity))
                                mvr.EmissiveFlags |= Movers.EmissiveFlag.ReplaceIntensity;
                            if (entity.Bools.Get(ShortGuids.replace_tint))
                                mvr.EmissiveFlags |= Movers.EmissiveFlag.ReplaceTint;
                            mvr.EmissiveIntensityMultiplier = ResolveModelReferenceEmissiveIntensity(entity, isTemplate);
                            mvr.EmissiveRadiosityMultiplier = Math.Max(0.0f, entity.Floats.Get(ShortGuids.radiosity_multiplier));
                            ApplyMoverZones(mvr, entity);
                            mvr.LightingMasterID = entity.LightingMaster;
                            AddMover(entity, mvr, isTemplate);
                        }
                    }
                    break;
                case FunctionType.NavMeshArea:

                    break;
                case FunctionType.NavMeshBarrier:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                        AddResourceEntry(entity);
                    if (!isDeleted && !isTemplate)
                    {
                        CollisionMaps.COLLISION_MAPPING newMap = new CollisionMaps.COLLISION_MAPPING()
                        {
                            Entity = entity.Handle,
                            Flags = (CollisionMaps.CollisionFlags)CollisionMaps.CollisionType.PATH_CLOSED |
                                    CollisionMaps.CollisionFlags.WORLD |
                                    CollisionMaps.CollisionFlags.FIXED |
                                    CollisionMaps.CollisionFlags.PREBUILT,
                            ResourceGUID = GetResourceID(entity),
                            ZoneID = ShortGuid.Invalid
                        };
                        if (!isRequiredAssets)
                        {
                            newMap.CollisionInstance = AllocateHavokBoxInstance(entity, newMap.Flags);
                            lock (_collisionMapsLock)
                            {
                                _level.CollisionMaps.Entries.Add(newMap);
                            }
                        }
                    }
                    break;
                case FunctionType.NavMeshExclusionArea:

                    break;
                case FunctionType.NavMeshReachabilitySeedPoint:

                    break;
                case FunctionType.NavMeshWalkablePlatform:

                    break;
                case FunctionType.ParticleEmitterReference:
                    {
                        // See task #43 - this guard is the SCI_Hub / Tech_Hub trade-off. Emitting templates
                        // fixes SCI_Hub's load crash but breaks Tech_Hub, which then crashes in
                        // update_parameters ~28s in.
                        //
                        // Retail never ships a mover for a template (prefab) FX emitter. Joining our
                        // instanced mover set to the shipped MVR by entity handle, isTemplate separates
                        // the two sets exactly on every level checked. A template is a definition the
                        // spawner instantiates at runtime, so pre-instancing it hands the engine a second
                        // copy of an emitter it is about to create itself.
                        if (isDeleted || isTemplate)
                            break;
                        if (isRequiredAssets && !EmitRequiredAssetParticles)
                            break;

                        Resources.Resource resource = AddResourceEntry(entity);

                        Movers.MOVER_DESCRIPTOR mvr = new Movers.MOVER_DESCRIPTOR();
                        mvr.Transform = entity.CalculateWorldTransformMatrix();
                        if (entity.Integers.Get(ShortGuids.CPU) == 1)
                        {
                            //model is CPU_PARTICLE_MODEL

                            //requires_script

                            mvr.GPUConstants.SetAs<DYNAMIC_FX_GPU_CONSTANTS>(new DYNAMIC_FX_GPU_CONSTANTS()
                            {
                                 ExpiryTime = entity.Floats.Get(ShortGuids.SYSTEM_EXPIRY_TIME),
                                 //generate random number
                            });
                            mvr.RenderConstants.SetAs<DYNAMIC_PFX_PARAMS>(new DYNAMIC_PFX_PARAMS()
                            {
                                DrawPass = entity.Integers.Get(ShortGuids.DRAW_PASS),
                                Entity = entity.Handle
                            });
                        }
                        else
                        {
                            //model is 1000_PARTICLE_CUBE

                            PARTICLE_GPU_CONSTANTS gpuConstants = new PARTICLE_GPU_CONSTANTS();
                            //gpuConstants.RandomNumber <- random number, is this important?
                            gpuConstants.ExpiryTime = entity.Floats.Get(ShortGuids.SYSTEM_EXPIRY_TIME);
                            gpuConstants.AspectRatio = entity.Floats.Get(ShortGuids.ASPECT_RATIO);
                            gpuConstants.FadeAtDistance = entity.Floats.Get(ShortGuids.FADE_AT_DISTANCE);
                            gpuConstants.AlphaIn = entity.Floats.Get(ShortGuids.ALPHA_IN) * 0.01f;
                            gpuConstants.AlphaOut = entity.Floats.Get(ShortGuids.ALPHA_OUT) * 0.01f;
                            gpuConstants.AlphaRefValue = entity.Floats.Get(ShortGuids.ALPHA_REF_VALUE);
                            gpuConstants.SizeStartMin = entity.Floats.Get(ShortGuids.SIZE_START_MIN);
                            gpuConstants.SizeStartMax = entity.Floats.Get(ShortGuids.SIZE_START_MAX);
                            gpuConstants.SizeEndMin = entity.Floats.Get(ShortGuids.SIZE_END_MIN);
                            gpuConstants.SizeEndMax = entity.Floats.Get(ShortGuids.SIZE_END_MAX);
                            gpuConstants.MaskAmountMin = entity.Floats.Get(ShortGuids.MASK_AMOUNT_MIN);
                            gpuConstants.MaskAmountMax = entity.Floats.Get(ShortGuids.MASK_AMOUNT_MAX);
                            gpuConstants.MaskAmountMidpoint = entity.Floats.Get(ShortGuids.MASK_AMOUNT_MIDPOINT);
                            gpuConstants.ColourScaleMin = entity.Floats.Get(ShortGuids.COLOUR_SCALE_MIN);
                            gpuConstants.ColourScaleMax = entity.Floats.Get(ShortGuids.COLOUR_SCALE_MAX);
                            gpuConstants.ParticleExpiryTimeMin = entity.Floats.Get(ShortGuids.PARTICLE_EXPIRY_TIME_MIN);
                            gpuConstants.ParticleExpiryTimeMax = entity.Floats.Get(ShortGuids.PARTICLE_EXPIRY_TIME_MAX);
                            gpuConstants.Wind = new Vector3(entity.Floats.Get(ShortGuids.WIND_X), entity.Floats.Get(ShortGuids.WIND_Y), entity.Floats.Get(ShortGuids.WIND_Z));
                            // Retail stores a random per-system slot in RandomNumber/VertexOffset, but the
                            // pool layout it indexes is the RETAIL tool's, not ours - randomising them here
                            // KILLED live FX. All-zero offsets are what we have always shipped and they
                            // render correctly, so they stay zero deliberately.
                            mvr.GPUConstants.SetAs<PARTICLE_GPU_CONSTANTS>(gpuConstants);

                            PARTICLE_PARAMS cpuConstants = new PARTICLE_PARAMS();
                            int particleCount = entity.Integers.Get(ShortGuids.PARTICLE_COUNT);
                            cpuConstants.NumVerts = 2 * particleCount * 4;
                            cpuConstants.PrimitiveCount = 2 * particleCount;
                            cpuConstants.VertexOffset = (int)(gpuConstants.RandomNumber * (float)(1000 - particleCount)) * 4;
                            cpuConstants.DrawPass = entity.Integers.Get(ShortGuids.DRAW_PASS);
                            cpuConstants.BoundingBoxMax = entity.Vectors.Get(ShortGuids.bounds_max);
                            cpuConstants.BoundingBoxMin = entity.Vectors.Get(ShortGuids.bounds_min);
                            cpuConstants.Entity = entity.Handle;
                            mvr.RenderConstants.SetAs<PARTICLE_PARAMS>(cpuConstants);
                        }
                        mvr.RenderableElements = ApplyFxMaterial(((FunctionEntity)entity.Entity).GetResource(ResourceType.RENDERABLE_INSTANCE, true)?.RenderableInstance, entity);
                        mvr.RenderableElements = UseRequiredModel(mvr.RenderableElements,
                            entity.Integers.Get(ShortGuids.CPU) == 1
                                ? RequiredModels.Model.REQUIRED_MODEL_CPU_PARTICLE_MODEL
                                : RequiredModels.Model.REQUIRED_MODEL_1000_PARTICLE_CUBE);
                        mvr.Resource = resource;
                        if (mvr.RenderableElements != null && mvr.RenderableElements.Count > 0 && mvr.RenderableElements[0].Material != null && mvr.RenderableElements[0].Material.Shader != null)
                        {
                            if ((mvr.RenderableElements[0].Material.Shader.UbershaderRequirementFlags & (1L << (int)SHADER_REQUIREMENTS.APPROXIMATE_LIGHTING)) == 0)
                            {
                                // todo - is this correct?
                                if (entity.Bools.Get(ShortGuids.include_in_planar_reflections))
                                    mvr.CullFlags |= Movers.CullFlag.INCLUDE_IN_REFLECTIVE;
                                else if (entity.ParentCompositeInstanceEntity != null && entity.ParentCompositeInstanceEntity.Bools.Get(ShortGuids.include_in_planar_reflections))
                                    mvr.CullFlags |= Movers.CullFlag.INCLUDE_IN_REFLECTIVE;
                            }
                            if (mvr.RenderableElements[0].Material.Priority >= 59 && mvr.RenderableElements[0].Material.Priority <= 80)
                            {
                                mvr.CullFlags |= Movers.CullFlag.NO_CAST_SHADOWS;
                            }
                            if ((mvr.RenderableElements[0].Material.Shader.UbershaderRequirementFlags & (1L << (int)SHADER_REQUIREMENTS.RIBBON)) == 0 ||
                                ((mvr.RenderableElements[0].Material.Shader.UbershaderRequirementFlags & (1L << (int)SHADER_REQUIREMENTS.PARTICLE)) == 0 && (mvr.RenderableElements[0].Material.Shader.UbershaderRequirementFlags & (1L << (int)SHADER_REQUIREMENTS.CPU)) == 0))
                            {
                                //dynamic geometry
                                mvr.CullFlags |= Movers.CullFlag.NO_CAST_SHADOWS;
                            }
                            if ((mvr.RenderableElements[0].Material.Shader.UbershaderRequirementFlags & (1L << (int)SHADER_REQUIREMENTS.STREAMER)) == 0)
                            {
                                mvr.CullFlags |= Movers.CullFlag.NO_CAST_SHADOWS;
                            }
                        }
                        if (entity.Integers.Get(ShortGuids.CPU) != 1)
                        {
                            mvr.CullFlags |= Movers.CullFlag.NO_CAST_SHADOWS;
                        }
                        mvr.Entity = entity.Handle;
                        ApplyMoverZones(mvr, entity);
                        mvr.LightingMasterID = entity.LightingMaster;
                        AddMover(entity, mvr, isTemplate);
                    }
                    break;
                case FunctionType.PathfindingAlienBackstageNode:

                    break;
                case FunctionType.PathfindingManualNode:

                    break;
                case FunctionType.PathfindingTeleportNode:

                    break;
                case FunctionType.PathfindingWaitNode:

                    break;
                case FunctionType.PhysicsModifyGravity:

                    break;
                case FunctionType.PhysicsSystem:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                    {
                        ResourceReference physicsSystem = function.GetResource(ResourceType.DYNAMIC_PHYSICS_SYSTEM);
                        int systemIndex = physicsSystem?.PhysicsSystem?.SystemIndex ?? physicsSystem?.PhysicsSystemIndex ?? -1;
                        if (physicsSystem == null || systemIndex == -1)
                        {
                            //Should warn here!
                            break;
                        }

                        HavokPackfile.PhysicsSystem template = physicsSystem.PhysicsSystem ?? _level.Physics?.GetPhysicsSystem(systemIndex);
                        if (template == null)
                        {
                            //Should warn here!
                            break;
                        }

                        (Vector3 position, Quaternion rotation) = entity.CalculateWorldPositionRotation();
                        lock (_physicsMapsLock)
                        {
                            _level.PhysicsMaps.Entries.Add(new PhysicsMaps.DYNAMIC_PHYSICS_SYSTEM()
                            {
                                PhysicsSystem = template,
                                composite_instance_id = entity.ThisCompositeInstance.InstanceID,
                                entity = entity.ParentCompositeInstanceEntity.Handle,
                                Position = position,
                                Rotation = rotation
                            });
                        }

                        AddResourceEntry(entity);
                    }
                    break;
                case FunctionType.ProjectiveDecal:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                    {
                        Movers.MOVER_DESCRIPTOR mvr = new Movers.MOVER_DESCRIPTOR();
                        mvr.Transform = entity.CalculateWorldTransformMatrix();
                        /* A projective decal is a plain CA_DECAL with no features, projected through the
                         * unit box - it has no authored renderable of its own to start from. No shipped
                         * level places one, so the shape comes from the required-model block, where
                         * UNITBOX is the only entry nothing else claims. */
                        List<RenderableElements.Element> decalReds =
                            ((FunctionEntity)entity.Entity).GetResource(ResourceType.RENDERABLE_INSTANCE, true)?.RenderableInstance;
                        Materials.Material decalMaterial = _materialFactory?.GetOrCreateMaterial(SHADER_LIST.CA_DECAL, 0, "PROJECTIVE_DECAL");
                        Models.CS2.Component.LOD.Submesh decalModel = RequiredModels.Resolve(_level?.Models, RequiredModels.Model.REQUIRED_MODEL_UNITBOX);
                        if (decalMaterial != null && decalModel != null)
                            decalReds = _materialFactory.BuildRun(decalModel, decalMaterial) ?? decalReds;
                        mvr.RenderableElements = decalReds;
                        mvr.Resource = AddResourceEntry(entity);
                        if (entity.Bools.Get(ShortGuids.include_in_planar_reflections))
                            mvr.CullFlags |= Movers.CullFlag.INCLUDE_IN_REFLECTIVE;
                        else if (entity.ParentCompositeInstanceEntity != null && entity.ParentCompositeInstanceEntity.Bools.Get(ShortGuids.include_in_planar_reflections))
                            mvr.CullFlags |= Movers.CullFlag.INCLUDE_IN_REFLECTIVE;
                        mvr.Entity = entity.Handle;
                        ApplyMoverZones(mvr, entity);
                        mvr.LightingMasterID = entity.LightingMaster;
                        AddMover(entity, mvr, isTemplate);
                    }
                    break;
                case FunctionType.RadiosityIsland:

                    break;
                case FunctionType.RadiosityProxy:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                        AddResourceEntry(entity);
                    //if (!isDeleted && !isTemplate && !isRequiredAssets)
                    //{
                    //    CollisionMaps.COLLISION_MAPPING newMap = new CollisionMaps.COLLISION_MAPPING()
                    //    {
                    //        Entity = new EntityHandle()
                    //        {
                    //            composite_instance_id = entity.ThisCompositeInstance.InstanceID,
                    //            entity_id = entity.Entity.shortGUID
                    //        },
                    //    };
                    //    lock (_collisionMapsLock)
                    //    {
                    //        if (!isTemplate && !isRequiredAssets)
                    //            _level.CollisionMaps.Entries.Add(newMap);
                    //    }
                    //}
                    break;
                case FunctionType.RegisterCharacterModel:

                    break;
                case FunctionType.RibbonEmitterReference:
                    // Held in step with ParticleEmitterReference above - see the note there for the
                    // measurements behind the isTemplate guard.
                    if (!isDeleted && !isRequiredAssets && !isTemplate)
                    {
                        Resources.Resource resource = AddResourceEntry(entity);

                        //same thing about early exiting - ENTITY2 resource happens above the exit, i'm confused what each do - need to investigate

                        Movers.MOVER_DESCRIPTOR mvr = new Movers.MOVER_DESCRIPTOR();
                        mvr.Transform = entity.CalculateWorldTransformMatrix();
                        mvr.GPUConstants.SetAs<DYNAMIC_FX_GPU_CONSTANTS>(new DYNAMIC_FX_GPU_CONSTANTS()
                        {
                            ExpiryTime = entity.Floats.Get(ShortGuids.SYSTEM_EXPIRY_TIME),
                            //generate a random number
                        });
                        mvr.RenderConstants.SetAs<DYNAMIC_PFX_PARAMS>(new DYNAMIC_PFX_PARAMS()
                        {
                            DrawPass = entity.Integers.Get(ShortGuids.DRAW_PASS),
                            Entity = entity.Handle
                        });
                        mvr.RenderableElements = ApplyFxMaterial(((FunctionEntity)entity.Entity).GetResource(ResourceType.RENDERABLE_INSTANCE, true)?.RenderableInstance, entity);
                        mvr.RenderableElements = UseRequiredModel(mvr.RenderableElements, RequiredModels.Model.REQUIRED_MODEL_CPU_RIBBON_MODEL);
                        mvr.Resource = resource;
                        if (mvr.RenderableElements != null && mvr.RenderableElements.Count > 0 && mvr.RenderableElements[0].Material != null && mvr.RenderableElements[0].Material.Shader != null)
                        {
                            if ((mvr.RenderableElements[0].Material.Shader.UbershaderRequirementFlags & (1L << (int)SHADER_REQUIREMENTS.APPROXIMATE_LIGHTING)) == 0)
                            {
                                // todo - is this correct?
                                if (entity.Bools.Get(ShortGuids.include_in_planar_reflections))
                                    mvr.CullFlags |= Movers.CullFlag.INCLUDE_IN_REFLECTIVE;
                                else if (entity.ParentCompositeInstanceEntity != null && entity.ParentCompositeInstanceEntity.Bools.Get(ShortGuids.include_in_planar_reflections))
                                    mvr.CullFlags |= Movers.CullFlag.INCLUDE_IN_REFLECTIVE;
                            }
                        }
                        mvr.Entity = entity.Handle;
                        //RibbonEmitterReference movers seem to always have NO_CAST_SHADOWS
                        mvr.CullFlags |= Movers.CullFlag.NO_CAST_SHADOWS;
                        ApplyMoverZones(mvr, entity);
                        mvr.LightingMasterID = entity.LightingMaster;
                        AddMover(entity, mvr, isTemplate);
                    }
                    break;
                case FunctionType.SimpleRefraction:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                    {
                        long features = 0;
                        if (entity.Bools.Get(ShortGuids.SECONDARY_NORMAL_MAPPING))
                            features |= 1L << (int)CA_SIMPLE_REFRACTION.FEATURES.SECONDARY_NORMAL_MAPPING;
                        if (entity.Bools.Get(ShortGuids.ALPHA_MASKING))
                            features |= 1L << (int)CA_SIMPLE_REFRACTION.FEATURES.ALPHA_MASKING;
                        if (entity.Bools.Get(ShortGuids.DISTORTION_OCCLUSION))
                            features |= 1L << (int)CA_SIMPLE_REFRACTION.FEATURES.DISTORTION_OCCLUSION;
                        if (entity.Bools.Get(ShortGuids.FLOW_UV_ANIMATION))
                            features |= 1L << (int)CA_SIMPLE_REFRACTION.FEATURES.FLOW_UV_ANIMATION;

                        /* Retail ships a mover for every one of these, so the authored material is kept
                         * and only re-pointed at the required mesh. */
                        Resources.Resource resource = AddResourceEntry(entity);
                        Movers.MOVER_DESCRIPTOR mvr = new Movers.MOVER_DESCRIPTOR();
                        mvr.Transform = entity.CalculateWorldTransformMatrix();
                        List<RenderableElements.Element> reds = ((FunctionEntity)entity.Entity).GetResource(ResourceType.RENDERABLE_INSTANCE, true)?.RenderableInstance;
                        /* The mask above is NOT applied. Read off ENG_ALIEN_NEST the entity parameters
                         * give 0x07 where the material retail ships for that same entity is 0x8A, so the
                         * parameter-to-feature mapping is wrong somewhere, and applying it swapped the
                         * material for a fresh one and lost the water. It is derived anyway so whoever
                         * fixes the mapping has it to hand. */
                        reds = UseRequiredModel(reds, RequiredModels.Model.REQUIRED_MODEL_REFRACTION);
                        mvr.RenderableElements = reds;
                        mvr.Resource = resource;
                        mvr.CullFlags |= Movers.CullFlag.NO_CAST_SHADOWS;
                        mvr.Entity = entity.Handle;
                        ApplyMoverZones(mvr, entity);
                        mvr.LightingMasterID = entity.LightingMaster;
                        AddMover(entity, mvr, isTemplate);
                    }
                    break;
                case FunctionType.SimpleWater:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                    {
                        Resources.Resource resource = AddResourceEntry(entity);
                        long features = 0;
                        if (entity.Bools.Get(ShortGuids.SECONDARY_NORMAL_MAPPING))
                            features |= 1L << (int)CA_SIMPLEWATER.FEATURES.SECONDARY_NORMAL_MAPPING;
                        if (entity.Bools.Get(ShortGuids.LOW_RES_ALPHA_PASS))
                            features |= 1L << (int)CA_SIMPLEWATER.FEATURES.LOW_RES_ALPHA_PASS;
                        if (entity.Bools.Get(ShortGuids.ALPHA_MASKING))
                            features |= 1L << (int)CA_SIMPLEWATER.FEATURES.ALPHA_MASKING;
                        if (entity.Bools.Get(ShortGuids.FLOW_MAPPING))
                            features |= 1L << (int)CA_SIMPLEWATER.FEATURES.FLOW_UV_ANIMATION;
                        if (entity.Bools.Get(ShortGuids.ENVIRONMENT_MAPPING))
                            features |= 1L << (int)CA_SIMPLEWATER.FEATURES.ENVIRONMENT_MAPPING;
                        if (entity.Bools.Get(ShortGuids.LOCALISED_ENVIRONMENT_MAPPING))
                            features |= 1L << (int)CA_SIMPLEWATER.FEATURES.LOCALISED_ENVIRONMENT_MAPPING;
                        if (entity.Bools.Get(ShortGuids.LOCALISED_ENVMAP_BOX_PROJECTION))
                            features |= 1L << (int)CA_SIMPLEWATER.FEATURES.LOCALISED_ENVMAP_BOX_PROJECTION;
                        if (entity.Bools.Get(ShortGuids.REFLECTIVE_MAPPING))
                            features |= 1L << (int)CA_SIMPLEWATER.FEATURES.REFLECTIVE_MAPPING;

                        /* Retail ships a mover for every one of these, so the authored material is kept
                         * and only re-pointed at the required mesh. */
                        Movers.MOVER_DESCRIPTOR mvr = new Movers.MOVER_DESCRIPTOR();
                        mvr.Transform = entity.CalculateWorldTransformMatrix();
                        List<RenderableElements.Element> reds = ((FunctionEntity)entity.Entity).GetResource(ResourceType.RENDERABLE_INSTANCE, true)?.RenderableInstance;
                        /* The mask above is NOT applied. Read off ENG_ALIEN_NEST the entity parameters
                         * give 0x07 where the material retail ships for that same entity is 0x8A, so the
                         * parameter-to-feature mapping is wrong somewhere, and applying it swapped the
                         * material for a fresh one and lost the water. It is derived anyway so whoever
                         * fixes the mapping has it to hand. */
                        reds = UseRequiredModel(reds, RequiredModels.Model.REQUIRED_MODEL_WATER);
                        mvr.RenderableElements = reds;
                        mvr.Resource = resource;
                        mvr.CullFlags |= Movers.CullFlag.NO_CAST_SHADOWS;
                        if (GetBoolIncludingCustom(entity, ShortGuids.disable_size_culling))
                            mvr.CullFlags |= Movers.CullFlag.NO_SIZE_CULLING;
                        mvr.Entity = entity.Handle;
                        ApplyMoverZones(mvr, entity);
                        mvr.LightingMasterID = entity.LightingMaster;
                        AddMover(entity, mvr, isTemplate);
                    }
                    break;
                case FunctionType.SoundBarrier:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                        AddResourceEntry(entity);
                    if (!isDeleted && !isTemplate)
                    {
                        bool bandAid = entity.Bools.Get(ShortGuids.band_aid);

                        CollisionMaps.COLLISION_MAPPING newMap = new CollisionMaps.COLLISION_MAPPING()
                        {
                            Entity = entity.Handle, 
                            Flags = (CollisionMaps.CollisionFlags)(bandAid ? CollisionMaps.CollisionType.SOUND : CollisionMaps.CollisionType.SOUND_BARRIER) |
                                    CollisionMaps.CollisionFlags.WORLD |
                                    CollisionMaps.CollisionFlags.FIXED |
                                    CollisionMaps.CollisionFlags.PREBUILT,
                            ResourceGUID = GetResourceID(entity),
                            ZoneID = ShortGuid.Invalid
                        };
                        if (!isRequiredAssets)
                        {
                            newMap.CollisionInstance = AllocateHavokBoxInstance(entity, newMap.Flags);
                            lock (_collisionMapsLock)
                            {
                                _level.CollisionMaps.Entries.Add(newMap);
                            }
                        }
                    }
                    break;
                case FunctionType.SoundEnvironmentMarker:
                    if (entity.Strings.Has(ShortGuids.reverb_name))
                    {
                        string reverb = entity.Strings.Get(ShortGuids.reverb_name);
                        bool shouldAdd = !string.IsNullOrWhiteSpace(reverb);
                        for (int i = 0; i < _level.SoundEnvironmentData.Entries.Count; i++)
                        {
                            if (_level.SoundEnvironmentData.Entries[i].ToLower() == reverb.ToLower())
                            {
                                shouldAdd = false;
                                break;
                            }
                        }
                        if (shouldAdd)
                            _level.SoundEnvironmentData.Entries.Add(reverb);
                    }
                    break;
                case FunctionType.SoundLevelInitialiser:

                    break;
                case FunctionType.SoundNetworkNode:

                    break;
                case FunctionType.SpottingExclusionArea:

                    break;
                case FunctionType.SurfaceEffectBox:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                    {
                        long features = 1L << (int)CA_EFFECT_OVERLAY.FEATURES.BOX;
                        if (entity.Bools.Get(ShortGuids.WS_LOCKED))
                            features |= 1L << (int)CA_EFFECT_OVERLAY.FEATURES.WS_LOCKED;
                        if (entity.Bools.Get(ShortGuids.ENVMAP))
                            features |= 1L << (int)CA_EFFECT_OVERLAY.FEATURES.ENVMAP;
                        Resources.Resource resource = AddResourceEntry(entity);
                        Movers.MOVER_DESCRIPTOR mvr = new Movers.MOVER_DESCRIPTOR();
                        mvr.Transform = entity.CalculateWorldTransformMatrix();
                        mvr.RenderableElements = ApplyShaderFeatureMaterial(
                            ((FunctionEntity)entity.Entity).GetResource(ResourceType.RENDERABLE_INSTANCE, true)?.RenderableInstance,
                            entity, features);
                        mvr.RenderableElements = UseRequiredModel(mvr.RenderableElements, RequiredModels.Model.REQUIRED_MODEL_FOGBOX);
                        mvr.Resource = resource;
                        mvr.Entity = entity.Handle;
                        mvr.CullFlags |= Movers.CullFlag.NO_CAST_SHADOWS; // i think?
                        if (entity.Bools.Get(ShortGuids.ENVMAP))
                            mvr.EnvironmentMap = entity.EnvironmentMap;
                        ApplyMoverZones(mvr, entity);
                        mvr.LightingMasterID = entity.LightingMaster;
                        AddMover(entity, mvr, isTemplate);
                    }
                    break;
                case FunctionType.SurfaceEffectSphere:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                    {
                        long features = 1L << (int)CA_EFFECT_OVERLAY.FEATURES.SPHERE;
                        if (entity.Bools.Get(ShortGuids.WS_LOCKED))
                            features |= 1L << (int)CA_EFFECT_OVERLAY.FEATURES.WS_LOCKED;
                        if (entity.Bools.Get(ShortGuids.ENVMAP))
                            features |= 1L << (int)CA_EFFECT_OVERLAY.FEATURES.ENVMAP;
                        Resources.Resource resource = AddResourceEntry(entity);
                        Movers.MOVER_DESCRIPTOR mvr = new Movers.MOVER_DESCRIPTOR();
                        mvr.Transform = entity.CalculateWorldTransformMatrix();
                        mvr.RenderableElements = ApplyShaderFeatureMaterial(
                            ((FunctionEntity)entity.Entity).GetResource(ResourceType.RENDERABLE_INSTANCE, true)?.RenderableInstance,
                            entity, features);
                        mvr.RenderableElements = UseRequiredModel(mvr.RenderableElements, RequiredModels.Model.REQUIRED_MODEL_FOGSPHERE);
                        mvr.Resource = resource;
                        mvr.Entity = entity.Handle;
                        mvr.CullFlags |= Movers.CullFlag.NO_CAST_SHADOWS;
                        if (entity.Bools.Get(ShortGuids.ENVMAP))
                            mvr.EnvironmentMap = entity.EnvironmentMap;
                        ApplyMoverZones(mvr, entity);
                        mvr.LightingMasterID = entity.LightingMaster;
                        AddMover(entity, mvr, isTemplate);
                    }
                    break;
                case FunctionType.TRAV_1ShotClimbUnder:
                case FunctionType.TRAV_1ShotFloorVentEntrance:
                case FunctionType.TRAV_1ShotFloorVentExit:
                case FunctionType.TRAV_1ShotLeap:
                case FunctionType.TRAV_1ShotSpline:
                case FunctionType.TRAV_1ShotVentEntrance:
                case FunctionType.TRAV_1ShotVentExit:
                case FunctionType.TRAV_ContinuousBalanceBeam:
                case FunctionType.TRAV_ContinuousCinematicSidle:
                case FunctionType.TRAV_ContinuousClimbingWall:
                case FunctionType.TRAV_ContinuousLadder:
                case FunctionType.TRAV_ContinuousLedge:
                case FunctionType.TRAV_ContinuousPipe:
                case FunctionType.TRAV_ContinuousTightGap:
                    if (!isDeleted && !isTemplate && !isRequiredAssets)
                        AddResourceEntry(entity);
                    break;
                case FunctionType.Zone:

                    break;
            }
        }

        private Resources.Resource AddResourceEntry(InstancedEntity entity)
        {
            lock (_resourcesLock)
            {
                return _level.Resources.AddUniqueResource(GetResourceID(entity), entity.ThisCompositeInstance.InstanceID);
            }
        }

        //Rebuild level states from the instanced ExclusiveMaster entities
        private void BuildExclusiveMasterStates()
        {
            if (_level.StateResources == null)
                _level.StateResources = new List<Level.State>();

            Level.State state0 = _level.StateResources.Count > 0 ? _level.StateResources[0] : new Level.State();
            if (_level.StateResources.Count == 0)
                _level.StateResources.Add(state0);

            List<InstancedEntity> masters = _exclusiveMasters.GroupBy(e => (e.ThisCompositeInstance.InstanceID.AsUInt32, GetResourceID(e).AsUInt32)).Select(g => g.First()).ToList();

            var remaining = new Dictionary<(uint, uint), InstancedEntity>(masters.Count);
            for (int i = 0; i < masters.Count; i++)
            {
                InstancedEntity master = masters[i];
                remaining[(master.ThisCompositeInstance.InstanceID.AsUInt32, GetResourceID(master).AsUInt32)] = master;
            }

            var rebuilt = new List<Level.State>(_level.StateResources.Count);
            rebuilt.Add(state0);

            // THIS LOGIC IS TEMPORARY!!
            // - If I can look up an existing ExclusiveMaster state, keep it
            // - If I can't, copy from state 0 (the default state)
            // This is really NOT IDEAL though - we should generate this data here instead. It includes navmesh and cover, and is built off the entities given to the masters.

            for (int i = 1; i < _level.StateResources.Count; i++)
            {
                Level.State existing = _level.StateResources[i];
                if (existing == null)
                    continue;

                InstancedEntity match = null;
                (uint, uint) matchKey = default;

                if (existing.ExclusiveMaster != null)
                {
                    foreach (var kvp in remaining)
                    {
                        InstancedEntity candidate = kvp.Value;
                        if (candidate.Entity == existing.ExclusiveMaster &&
                            candidate.ThisCompositeInstance.InstanceID == existing.CompositeInstanceId)
                        {
                            match = candidate;
                            matchKey = kvp.Key;
                            break;
                        }
                    }
                }
                else if (existing.Resource != null)
                {
                    matchKey = (existing.Resource.composite_instance_id.AsUInt32, existing.Resource.resource_id.AsUInt32);
                    remaining.TryGetValue(matchKey, out match);
                }

                if (match == null)
                    continue;

                existing.ExclusiveMaster = match.Entity;
                existing.CompositeInstanceId = match.ThisCompositeInstance.InstanceID;
                existing.Resource = AddResourceEntry(match);
                rebuilt.Add(existing);
                remaining.Remove(matchKey);
            }

            string world = _level.Filepath + (_level.Patched ? "_PATCH" : "") + "/WORLD/";
            foreach (InstancedEntity master in remaining.Values.OrderBy(e => e.ThisCompositeInstance.InstanceID.AsUInt32).ThenBy(e => GetResourceID(e).AsUInt32))
            {
                int stateIndex = rebuilt.Count;
                string statePath = world + "STATE_" + stateIndex + "/";
                rebuilt.Add(CreateStateFromState0(state0, statePath, master));
            }

            _level.StateResources = rebuilt;
        }
        private Level.State CreateStateFromState0(Level.State state0, string stateDirectory, InstancedEntity master)
        {
            Directory.CreateDirectory(stateDirectory);

            string coverPath = Path.Combine(stateDirectory, "COVER");
            string navMeshPath = Path.Combine(stateDirectory, "NAV_MESH");

            TryCopyStateFile(state0?.Cover?.Filepath, coverPath);
            TryCopyStateFile(state0?.NavMesh?.Filepath, navMeshPath);

            return new Level.State()
            {
                ExclusiveMaster = master.Entity,
                CompositeInstanceId = master.ThisCompositeInstance.InstanceID,
                Resource = AddResourceEntry(master),
                Cover = new Cover(coverPath),
                NavMesh = new NavigationMesh(navMeshPath)
            };
        }
        private static void TryCopyStateFile(string sourcePath, string destPath)
        {
            if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
                return;
            File.Copy(sourcePath, destPath, true);
        }


        //A bool the entity's type may not declare: its value (or a link into it) when the type has it, else one added to the entity
        //itself. The entity template only carries the parameters the type declares, so Bools.Get alone reads an added one as false.
        private static bool GetBoolIncludingCustom(InstancedEntity entity, ShortGuid name)
        {
            if (entity.Bools.Get(name))
                return true;
            Parameter p = entity.Entity?.GetParameter(name);
            switch (p?.content)
            {
                case cBool b: return b.value;
                case cInteger i: return i.value == 1;
                case cFloat f: return f.value == 1.0f;
                case cString s: return s.value != null && s.value.ToUpper() == "TRUE";
            }
            return false;
        }

        //Utility for working out the emissive intensity multiplier for mover - not quite right yet, but a good match
        private static float ResolveModelReferenceEmissiveIntensity(InstancedEntity entity, bool isTemplate)
        {
            if (isTemplate || entity.Bools.Get(ShortGuids.is_template))
                return 0.0f;
            if (!entity.Bools.Get(ShortGuids.light_on_reset))
                return 0.0f;

            // Follows the link the same way a light's intensity does, and for the same measured reason:
            // the "only some link sources count" test reads 1.0 where the level authored 0.05.
            float intensity;
            if (entity.Floats.Links.TryGetValue(ShortGuids.intensity_multiplier, out List<Tuple<ShortGuid, InstancedEntity>> links) && links.Count > 0)
            {
                intensity = entity.Floats.Get(ShortGuids.intensity_multiplier);
            }
            else if (entity.Floats.Values.TryGetValue(ShortGuids.intensity_multiplier, out float value))
            {
                intensity = value;
            }
            else
            {
                intensity = 1.0f;
            }
            return Math.Max(0.0f, intensity);
        }

        // A light's intensity_multiplier resolves like any other parameter: whatever drives it wins, then
        // the entity's own value, then 1 for a light that never mentions it. Judging which link sources
        // count as "static" and falling back to the local value for the rest was tried and is much worse
        // - scored against the Colour retail's own light movers carry, following the link is right on
        // 92-99.5% of lights on every level while the static test manages 43-77%. Gating on
        // light_on_reset is wrong in the other direction: it darkens lights retail leaves lit.
        public static float ResolveLightIntensityMultiplier(InstancedEntity entity)
        {
            if (entity.Floats.Links.TryGetValue(ShortGuids.intensity_multiplier, out List<Tuple<ShortGuid, InstancedEntity>> links) && links.Count > 0)
                return Math.Max(0.0f, entity.Floats.Get(ShortGuids.intensity_multiplier));

            if (entity.Floats.Values.TryGetValue(ShortGuids.intensity_multiplier, out float value))
                return Math.Max(0.0f, value);

            return 1.0f;
        }

        private static ShortGuid GetResourceID(InstancedEntity entity)
        {
            //Resource IDs for PhysicsSystem entities are always 'DYNAMIC_PHYSICS_SYSTEM'.
            ShortGuid resourceID = ((FunctionEntity)entity.Entity).function == FunctionType.PhysicsSystem ? ShortGuids.DYNAMIC_PHYSICS_SYSTEM : entity.Entity.shortGUID;
            if (resourceID == entity.Entity.shortGUID)
            {
                Parameter resource = entity.Entity.GetParameter(ShortGuids.resource);
                if (resource?.content != null && resource.content.dataType == DataType.RESOURCE)
                {
                    //In the case that the resource is a parameter, we take that ID, which is actually based on a hash of the entity name instead of the direct entity ID.
                    resourceID = ((cResource)resource.content).shortGUID;
                }
            }
            return resourceID;
        }
    }
}
#endif