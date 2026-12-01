// GENERATED: scripts/generate-learning-catalogue-models.py; do not edit.
// Contract SHA-256: 0e20d6edd662ec29e5ebe1be378d94ac890a2097023fb81c778d5dbbcfea0edb
// Transport DTOs only. Never infer authorization or publication from these values.

class LearningCatalogueCategoryDto {
  final String categoryId;
  final String name;
  LearningCatalogueCategoryDto({required this.categoryId, required this.name});
  factory LearningCatalogueCategoryDto.fromJson(Map<String, dynamic> json) => LearningCatalogueCategoryDto(
    categoryId: json['categoryId'] as String,
    name: json['name'] as String,
  );
  Map<String, dynamic> toJson() => {
    'categoryId': categoryId,
    'name': name,
  };
}

class LearningCatalogueSkillDto {
  final String skillId;
  final String categoryId;
  final String name;
  LearningCatalogueSkillDto({required this.skillId, required this.categoryId, required this.name});
  factory LearningCatalogueSkillDto.fromJson(Map<String, dynamic> json) => LearningCatalogueSkillDto(
    skillId: json['skillId'] as String,
    categoryId: json['categoryId'] as String,
    name: json['name'] as String,
  );
  Map<String, dynamic> toJson() => {
    'skillId': skillId,
    'categoryId': categoryId,
    'name': name,
  };
}

class LearningCatalogueResponse {
  final String revision;
  final List<LearningCatalogueCategoryDto> categories;
  final List<LearningCatalogueSkillDto> skills;
  LearningCatalogueResponse({required this.revision, required this.categories, required this.skills});
  factory LearningCatalogueResponse.fromJson(Map<String, dynamic> json) => LearningCatalogueResponse(
    revision: json['revision'] as String,
    categories: List<LearningCatalogueCategoryDto>.unmodifiable((json['categories'] as List<dynamic>).map((value) => LearningCatalogueCategoryDto.fromJson(value as Map<String, dynamic>))),
    skills: List<LearningCatalogueSkillDto>.unmodifiable((json['skills'] as List<dynamic>).map((value) => LearningCatalogueSkillDto.fromJson(value as Map<String, dynamic>))),
  );
  Map<String, dynamic> toJson() => {
    'revision': revision,
    'categories': categories.map((value) => value.toJson()).toList(),
    'skills': skills.map((value) => value.toJson()).toList(),
  };
}

class LearningSelectionUpdateRequest {
  final String expectedRevision;
  final List<String> teachingSkills;
  final List<String> learningSkills;
  LearningSelectionUpdateRequest({required this.expectedRevision, required this.teachingSkills, required this.learningSkills});
  factory LearningSelectionUpdateRequest.fromJson(Map<String, dynamic> json) => LearningSelectionUpdateRequest(
    expectedRevision: json['expectedRevision'] as String,
    teachingSkills: List<String>.unmodifiable((json['teachingSkills'] as List<dynamic>).cast<String>()),
    learningSkills: List<String>.unmodifiable((json['learningSkills'] as List<dynamic>).cast<String>()),
  );
  Map<String, dynamic> toJson() => {
    'expectedRevision': expectedRevision,
    'teachingSkills': teachingSkills,
    'learningSkills': learningSkills,
  };
}

class LearningGoalUpdateRequest {
  final String expectedRevision;
  final String text;
  LearningGoalUpdateRequest({required this.expectedRevision, required this.text});
  factory LearningGoalUpdateRequest.fromJson(Map<String, dynamic> json) => LearningGoalUpdateRequest(
    expectedRevision: json['expectedRevision'] as String,
    text: json['text'] as String,
  );
  Map<String, dynamic> toJson() => {
    'expectedRevision': expectedRevision,
    'text': text,
  };
}

class LearningRevisionRequest {
  final String expectedRevision;
  LearningRevisionRequest({required this.expectedRevision});
  factory LearningRevisionRequest.fromJson(Map<String, dynamic> json) => LearningRevisionRequest(
    expectedRevision: json['expectedRevision'] as String,
  );
  Map<String, dynamic> toJson() => {
    'expectedRevision': expectedRevision,
  };
}

class LearningHomeSkill {
  final String id;
  final String skillId;
  final int kind;
  LearningHomeSkill({required this.id, required this.skillId, required this.kind});
  factory LearningHomeSkill.fromJson(Map<String, dynamic> json) => LearningHomeSkill(
    id: json['id'] as String,
    skillId: json['skillId'] as String,
    kind: json['kind'] as int,
  );
  Map<String, dynamic> toJson() => {
    'id': id,
    'skillId': skillId,
    'kind': kind,
  };
}

class LearningHomeGoal {
  final String id;
  final String text;
  LearningHomeGoal({required this.id, required this.text});
  factory LearningHomeGoal.fromJson(Map<String, dynamic> json) => LearningHomeGoal(
    id: json['id'] as String,
    text: json['text'] as String,
  );
  Map<String, dynamic> toJson() => {
    'id': id,
    'text': text,
  };
}

class LearningHomeView {
  final String revision;
  final List<LearningHomeSkill> skills;
  final List<LearningHomeGoal> goals;
  LearningHomeView({required this.revision, required this.skills, required this.goals});
  factory LearningHomeView.fromJson(Map<String, dynamic> json) => LearningHomeView(
    revision: json['revision'] as String,
    skills: List<LearningHomeSkill>.unmodifiable((json['skills'] as List<dynamic>).map((value) => LearningHomeSkill.fromJson(value as Map<String, dynamic>))),
    goals: List<LearningHomeGoal>.unmodifiable((json['goals'] as List<dynamic>).map((value) => LearningHomeGoal.fromJson(value as Map<String, dynamic>))),
  );
  Map<String, dynamic> toJson() => {
    'revision': revision,
    'skills': skills.map((value) => value.toJson()).toList(),
    'goals': goals.map((value) => value.toJson()).toList(),
  };
}

class LearningHomeResult {
  final int state;
  final LearningHomeView home;
  LearningHomeResult({required this.state, required this.home});
  factory LearningHomeResult.fromJson(Map<String, dynamic> json) => LearningHomeResult(
    state: json['state'] as int,
    home: LearningHomeView.fromJson(json['home'] as Map<String, dynamic>),
  );
  Map<String, dynamic> toJson() => {
    'state': state,
    'home': home.toJson(),
  };
}
